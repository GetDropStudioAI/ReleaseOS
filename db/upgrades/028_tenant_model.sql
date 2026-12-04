-- Upgrade 028 (REOS-199; D45, D66): the tenant model. A Tenant sits above workspaces; every existing install becomes ONE default tenant containing all its workspaces, users and rows.
-- From: migrations 20261204015145_Schema + 20261204015209_Triggers (after 027).
-- To:   migrations 20261204033411_Schema + 20261204033431_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/028_tenant_model.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 028"):
--  * New table: Tenants, with its one row, 'default'.
--  * TenantId (TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)) is added in place to Users, Workspaces and the 65 root tables (every table with WorkspaceId):
--    ALTER TABLE ADD COLUMN puts it after the last column, before any table constraint, which is where db/schema.sql has it. Nothing is rebuilt. The column DEFAULT puts every
--    existing row in the default tenant, so no row changes meaning: the data is preserved and each workspace stays exactly where it was (a test upgrades a populated database and compares every row).
--    A column with a REFERENCES clause and a non-NULL default can only be added with foreign keys off; the foreign_key_check at the end proves the result.
--  * Triggers: 132 new (a tenant never crosses: a root row keeps the tenant of its workspace, a workspace or person never changes tenant, a member is of the person's own tenant),
--    and the five triggers that write audit rows now write the train's tenant too. Every trigger is dropped first and all of db/schema.sql's triggers are created last, in file order:
--    same-event triggers fire newest-first, and the five changed triggers must keep their place among their siblings. New indexes: 2.
-- Written against the state after 027. The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result:
-- the coordinator re-chains this script after whichever merges first, and renumbers it if it must.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261204015145_Schema,20261204015209_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- Every trigger is dropped first and re-created last, in file order (see above).
DROP TRIGGER trg_Audit_NoUpdate;
DROP TRIGGER trg_Audit_NoDelete;
DROP TRIGGER trg_GateTrans_NoUpdate;
DROP TRIGGER trg_GateTrans_NoDelete;
DROP TRIGGER trg_Baseline_NoUpdate;
DROP TRIGGER trg_Baseline_NoDelete;
DROP TRIGGER trg_GoNoGo_NoUpdate;
DROP TRIGGER trg_GoNoGo_NoDelete;
DROP TRIGGER trg_Dispatch_NoUpdate;
DROP TRIGGER trg_Dispatch_NoDelete;
DROP TRIGGER trg_Attachment_LockedNoDelete;
DROP TRIGGER trg_Attachment_LockedNoUpdate;
DROP TRIGGER trg_Gate_Transition;
DROP TRIGGER trg_Train_Transition;
DROP TRIGGER trg_Train_GateLockout;
DROP TRIGGER trg_Train_ExecutingRequiresGo;
DROP TRIGGER trg_Train_ExecutingNoExpiredConditions;
DROP TRIGGER trg_Train_ExecutingRequiresBaseline;
DROP TRIGGER trg_Train_ExecutingRequiresRollback;
DROP TRIGGER trg_Train_CompleteRequiresPir;
DROP TRIGGER trg_Gate_CertifyCapturesBaseline;
DROP TRIGGER trg_Gate_RequireActor;
DROP TRIGGER trg_Gate_LogTransition;
DROP TRIGGER trg_Gate_CertifyRequiresTasks;
DROP TRIGGER trg_Gate_ComplianceNeedsTask;
DROP TRIGGER trg_Gate_CertifyInOrder;
DROP TRIGGER trg_Gate_ComplianceCertifierRole;
DROP TRIGGER trg_Gate_CertifierNotTaskAuthor;
DROP TRIGGER trg_Gate_WaiveRequiresApproval;
DROP TRIGGER trg_Gate_CertifyLocksEvidence;
DROP TRIGGER trg_Waiver_ApproverRole;
DROP TRIGGER trg_Waiver_ApproverRoleInsert;
DROP TRIGGER trg_Waiver_DeclineRole;
DROP TRIGGER trg_Waiver_DeclineDistinct;
DROP TRIGGER trg_Waiver_ApprovedOrDeclined;
DROP TRIGGER trg_Override_NoUpdate;
DROP TRIGGER trg_Override_NoDelete;
DROP TRIGGER trg_Override_ApproverRole;
DROP TRIGGER trg_Task_ReopenDecertifies;
DROP TRIGGER trg_Task_InsertDecertifies;
DROP TRIGGER trg_Run_LiveRequiresExecuting;
DROP TRIGGER trg_Step_DependenciesDone;
DROP TRIGGER trg_Step_FreezeLockout;
DROP TRIGGER trg_Condition_RequiresConditionalGo;
DROP TRIGGER trg_Import_NoCommitWithErrors;
DROP TRIGGER trg_Train_KeyImmutable;
DROP TRIGGER trg_Train_AssignKey;
DROP TRIGGER trg_Train_TypeRules_Insert;
DROP TRIGGER trg_Train_TypeRules_Update;
DROP TRIGGER trg_ReleaseType_BetaFlagLocked;
DROP TRIGGER trg_Client_SegmentRules_Insert;
DROP TRIGGER trg_Client_SegmentRules_Update;
DROP TRIGGER trg_ClientDate_Rules_Insert;
DROP TRIGGER trg_ClientDate_Rules_Update;
DROP TRIGGER trg_Deployment_Transition;
DROP TRIGGER trg_DeploymentEvent_NoUpdate;
DROP TRIGGER trg_Step_RunPaused;
DROP TRIGGER trg_Approval_ApprovedNeedsAll;
DROP TRIGGER trg_Approval_Final;
DROP TRIGGER trg_ApprovalDecision_ApprovalOpen;
DROP TRIGGER trg_ApprovalDecision_Final;
DROP TRIGGER trg_ApprovalDecision_Eligible;
DROP TRIGGER trg_ApprovalDecision_Separation;
DROP TRIGGER trg_Ws_Holidays_Update;
DROP TRIGGER trg_Ws_TrainTemplates_Update;
DROP TRIGGER trg_Ws_CommTemplateLibrary_Update;
DROP TRIGGER trg_Ws_FreezeWindows_Update;
DROP TRIGGER trg_Ws_WebhookDestinations_Update;
DROP TRIGGER trg_Ws_Notifications_Update;
DROP TRIGGER trg_Ws_IcsTokens_Update;
DROP TRIGGER trg_Ws_ConnectorState_Update;
DROP TRIGGER trg_Ws_ReleaseTrains_Insert;
DROP TRIGGER trg_Ws_ReleaseTrains_Update;
DROP TRIGGER trg_Ws_Teams_Insert;
DROP TRIGGER trg_Ws_Teams_Update;
DROP TRIGGER trg_Ws_SyncAlerts_Insert;
DROP TRIGGER trg_Ws_SyncAlerts_Update;
DROP TRIGGER trg_Ws_ImportJobs_Insert;
DROP TRIGGER trg_Ws_ImportJobs_Update;
DROP TRIGGER trg_Ws_ExportJobs_Insert;
DROP TRIGGER trg_Ws_ExportJobs_Update;
DROP TRIGGER trg_Ws_AuditEvents_Insert;
DROP TRIGGER trg_Ws_TemplateGates_Insert;
DROP TRIGGER trg_Ws_TemplateGates_Update;
DROP TRIGGER trg_Ws_TemplateSteps_Insert;
DROP TRIGGER trg_Ws_TemplateSteps_Update;
DROP TRIGGER trg_Ws_TemplateCommSchedule_Insert;
DROP TRIGGER trg_Ws_TemplateCommSchedule_Update;
DROP TRIGGER trg_Ws_TrainTemplates_Insert;
DROP TRIGGER trg_Ws_TemplateTasks_Insert;
DROP TRIGGER trg_Ws_TemplateTasks_Update;
DROP TRIGGER trg_Ws_TemplateMilestones_Insert;
DROP TRIGGER trg_Ws_TemplateMilestones_Update;
DROP TRIGGER trg_Ws_StageGates_Insert;
DROP TRIGGER trg_Ws_StageGates_Update;
DROP TRIGGER trg_Ws_RunbookSteps_Insert;
DROP TRIGGER trg_Ws_RunbookSteps_Update;
DROP TRIGGER trg_Ws_TrainMilestones_Insert;
DROP TRIGGER trg_Ws_TrainMilestones_Update;
DROP TRIGGER trg_Ws_Blockers_Insert;
DROP TRIGGER trg_Ws_Blockers_Update;
DROP TRIGGER trg_Ws_CommTemplates_Insert;
DROP TRIGGER trg_Ws_CommTemplates_Update;
DROP TRIGGER trg_Ws_CommSchedule_Insert;
DROP TRIGGER trg_Ws_CommSchedule_Update;
DROP TRIGGER trg_Ws_BundledProducts_Update;
DROP TRIGGER trg_Ws_RunbookRuns_Update;
DROP TRIGGER trg_Ws_ChecklistTasks_Insert;
DROP TRIGGER trg_Ws_ChecklistTasks_Update;
DROP TRIGGER trg_Ws_StepExecutions_Insert;
DROP TRIGGER trg_Ws_StepExecutions_Update;
DROP TRIGGER trg_Ws_StepDependencies_Insert;
DROP TRIGGER trg_Ws_StepDependencies_Update;
DROP TRIGGER trg_Ws_CommDispatches_Insert;
DROP TRIGGER trg_Ws_FreezeOverrides_Insert;
DROP TRIGGER trg_Ws_MetricSnapshots_Insert;
DROP TRIGGER trg_Ws_MetricSnapshots_Update;
DROP TRIGGER trg_Ws_ReleaseTypes_Insert;
DROP TRIGGER trg_Ws_ReleaseTypes_Update;
DROP TRIGGER trg_Ws_ReleaseVersions_Update;
DROP TRIGGER trg_Ws_Environments_Insert;
DROP TRIGGER trg_Ws_Environments_Update;
DROP TRIGGER trg_Ws_Clients_Insert;
DROP TRIGGER trg_Ws_Clients_Update;
DROP TRIGGER trg_Ws_ReleaseClientDates_Insert;
DROP TRIGGER trg_Ws_ReleaseClientDates_Update;
DROP TRIGGER trg_Ws_CatalogServices_Insert;
DROP TRIGGER trg_Ws_CatalogServices_Update;
DROP TRIGGER trg_Ws_IngestKeys_Update;
DROP TRIGGER trg_Ws_ApiTokens_Insert;
DROP TRIGGER trg_Ws_ApiTokens_Update;
DROP TRIGGER trg_Ws_IdempotencyKeys_Insert;
DROP TRIGGER trg_Ws_IdempotencyKeys_Update;
DROP TRIGGER trg_Ws_TrainEnvironments_Insert;
DROP TRIGGER trg_Ws_TrainEnvironments_Update;
DROP TRIGGER trg_Ws_BundledProducts_Insert;
DROP TRIGGER trg_Ws_Deployments_Insert;
DROP TRIGGER trg_Ws_Deployments_Update;
DROP TRIGGER trg_Ws_MetricSamples_Insert;
DROP TRIGGER trg_Ws_MetricRollups_Insert;
DROP TRIGGER trg_Ws_ThresholdBreaches_Insert;
DROP TRIGGER trg_Ws_ControlActions_Insert;
DROP TRIGGER trg_Ws_MetricSamples_Update;
DROP TRIGGER trg_Ws_MetricRollups_Update;
DROP TRIGGER trg_Ws_ThresholdBreaches_Update;
DROP TRIGGER trg_Ws_DeploymentControlActions_Update;
DROP TRIGGER trg_Ws_ApprovalPolicies_Update;
DROP TRIGGER trg_Ws_PolicyRequirements_Insert;
DROP TRIGGER trg_Ws_PolicyRequirements_Update;
DROP TRIGGER trg_Ws_Approvals_Insert;
DROP TRIGGER trg_Ws_Approvals_Update;
DROP TRIGGER trg_Template_ApproverNotAuthor_Insert;
DROP TRIGGER trg_Template_ApproverNotAuthor_Update;
DROP TRIGGER trg_Gate_TemplateLocked_Insert;
DROP TRIGGER trg_Gate_TemplateLocked_Update;
DROP TRIGGER trg_Gate_TemplateLocked_Delete;
DROP TRIGGER trg_Ws_WebhookSubscriptions_Update;
DROP TRIGGER trg_Ws_WebhookDeliveries_Insert;
DROP TRIGGER trg_Ws_WebhookDeliveries_Update;
DROP TRIGGER trg_Ws_WebhookDeliveryAttempts_Insert;
DROP TRIGGER trg_Ws_WebhookDeliveryAttempts_Update;
DROP TRIGGER trg_Webhook_FinishedDeliveryIsFinal;
DROP TRIGGER trg_Ws_ChangeRequests_Insert;
DROP TRIGGER trg_Ws_ChangeRequests_Update;
DROP TRIGGER trg_Ws_CabMeetings_Insert;
DROP TRIGGER trg_Ws_CabMeetings_Update;
DROP TRIGGER trg_Ws_CabAgendaItems_Insert;
DROP TRIGGER trg_Ws_CabAgendaItems_Update;
DROP TRIGGER trg_Ws_CabAttendees_Insert;
DROP TRIGGER trg_Ws_CabAttendees_Update;
DROP TRIGGER trg_Ws_CabDecisions_Insert;
DROP TRIGGER trg_CabDecision_NoUpdate;
DROP TRIGGER trg_CabDecision_NoDelete;
DROP TRIGGER trg_Change_NoDelete;
DROP TRIGGER trg_CabMeeting_Transition;
DROP TRIGGER trg_Change_Transition;
DROP TRIGGER trg_Change_OnlyEmergencyBeforeApproval;
DROP TRIGGER trg_Change_DecisionOnRecord;
DROP TRIGGER trg_Change_EmergencyNeedsReview;
DROP TRIGGER trg_Change_ChairNotSoleApprover;
DROP TRIGGER trg_Change_Separation;
DROP TRIGGER trg_CabDecision_ChangeState;
DROP TRIGGER trg_CabDecision_Separation;
DROP TRIGGER trg_Ws_AiActions_Insert;
DROP TRIGGER trg_Ws_AiActions_Update;
DROP TRIGGER trg_AiAction_RecordIsImmutable;
DROP TRIGGER trg_AiAction_NoDelete;
DROP TRIGGER trg_AiAction_DecisionIsFinal;
DROP TRIGGER trg_Ws_AiAllowancePeriods_Update;
DROP TRIGGER trg_AiPeriod_RecordIsFixed;
DROP TRIGGER trg_AiPeriod_UsageNeverFalls;
DROP TRIGGER trg_AiPeriod_ReservationWithinAllowance;
DROP TRIGGER trg_AiPeriod_ChatCappedFirst;
DROP TRIGGER trg_AiPeriod_NoDelete;
DROP TRIGGER trg_Ws_AiUsageLedger_Insert;
DROP TRIGGER trg_Ws_AiUsageLedger_Update;
DROP TRIGGER trg_AiLedger_RecordIsFixed;
DROP TRIGGER trg_AiLedger_NoDelete;
DROP TRIGGER trg_AiLedger_SettledIsFinal;
DROP TRIGGER trg_Ws_AiCreditPacks_Insert;
DROP TRIGGER trg_Ws_AiCreditPacks_Update;
DROP TRIGGER trg_AiPack_Immutable;
DROP TRIGGER trg_AiPack_NoDelete;
DROP TRIGGER trg_Ws_EmailOutbox_Insert;
DROP TRIGGER trg_Ws_EmailOutbox_Update;
DROP TRIGGER trg_Ws_EmailSuppressions_Update;
DROP TRIGGER trg_Ws_NotificationPreferences_Insert;
DROP TRIGGER trg_Ws_NotificationPreferences_Update;
DROP TRIGGER trg_Email_MessageIsImmutable;
DROP TRIGGER trg_Email_FinishedIsFinal;
DROP TRIGGER trg_Ws_CabMeetingSeries_Insert;
DROP TRIGGER trg_Ws_CabMeetingSeries_Update;
DROP TRIGGER trg_Ws_CabMeetings_Series;
DROP TRIGGER trg_CabMeetings_SeriesFixed;
DROP TRIGGER trg_CabAttendee_ResponseStamp;
DROP TRIGGER trg_CabAttendee_ResponseOpen;
DROP TRIGGER trg_Ws_InboundWebhookEndpoints_Update;
DROP TRIGGER trg_Ws_InboundWebhookDeliveries_Insert;
DROP TRIGGER trg_Ws_InboundWebhookDeliveries_Update;
DROP TRIGGER trg_Inbound_EventIdentityIsFixed;
DROP TRIGGER trg_Inbound_FinishedDeliveryIsFinal;
DROP TRIGGER trg_Ws_JiraWritebackSettings_Update;
DROP TRIGGER trg_Ws_JiraWritebacks_Insert;
DROP TRIGGER trg_Ws_JiraWritebacks_Update;
DROP TRIGGER trg_Jira_WritebackIdentityIsFixed;
DROP TRIGGER trg_Jira_WritebackStartsPending;
DROP TRIGGER trg_Jira_WritebackNeedsApprover;
DROP TRIGGER trg_Jira_WritebackAppliedNeedsApproved;
DROP TRIGGER trg_Jira_WritebackSwitchedOn;
DROP TRIGGER trg_Ws_ExecDigestSettings_Update;
DROP TRIGGER trg_Ws_ExecDigestRecipients_Insert;
DROP TRIGGER trg_Ws_ExecDigestRecipients_Update;
DROP TRIGGER trg_Ws_ExecDigestSends_Update;
DROP TRIGGER trg_ExecDigest_SenderIsMember_Insert;
DROP TRIGGER trg_ExecDigest_SenderIsMember_Update;
DROP TRIGGER trg_ExecDigest_NeedsRecipient_Insert;
DROP TRIGGER trg_ExecDigest_NeedsRecipient_Update;
DROP TRIGGER trg_ExecDigest_RecipientIdentityIsFixed;
DROP TRIGGER trg_ExecDigest_SendIdentityIsFixed;
DROP TRIGGER trg_ExecDigest_CopyIsFixed;
DROP TRIGGER trg_ExecDigest_FinishedIsFinal;
DROP TRIGGER trg_Ws_MilestoneDependencies_Insert;
DROP TRIGGER trg_MilestoneDep_NoCycle;
DROP TRIGGER trg_MilestoneDep_IdentityIsFixed;
DROP TRIGGER trg_Ws_ScheduledReports_Update;
DROP TRIGGER trg_Ws_ScheduledReportRecipients_Insert;
DROP TRIGGER trg_Ws_ScheduledReportRecipients_Update;
DROP TRIGGER trg_Ws_ScheduledReportSends_Update;
DROP TRIGGER trg_ScheduledReport_OwnerIsMember_Insert;
DROP TRIGGER trg_ScheduledReport_OwnerIsMember_Update;
DROP TRIGGER trg_ScheduledReport_RecipientSameWorkspace;
DROP TRIGGER trg_ScheduledReport_SendSameWorkspace;
DROP TRIGGER trg_ScheduledReport_NeedsRecipient_Insert;
DROP TRIGGER trg_ScheduledReport_NeedsRecipient_Update;
DROP TRIGGER trg_ScheduledReport_KeepsLastRecipient;
DROP TRIGGER trg_ScheduledReport_RecipientIdentityIsFixed;
DROP TRIGGER trg_ScheduledReport_ReportIsFixed;
DROP TRIGGER trg_ScheduledReport_SendIdentityIsFixed;
DROP TRIGGER trg_ScheduledReport_CopyIsFixed;
DROP TRIGGER trg_ScheduledReport_CompletedIsFinal;
DROP TRIGGER trg_ScheduledReport_FinishedIsFinal;
DROP TRIGGER trg_Ws_ServiceNowWritebackSettings_Update;
DROP TRIGGER trg_Ws_ServiceNowChanges_Insert;
DROP TRIGGER trg_Ws_ServiceNowChanges_Update;
DROP TRIGGER trg_Ws_ServiceNowCabObservations_Insert;
DROP TRIGGER trg_Ws_ServiceNowCabObservations_Update;
DROP TRIGGER trg_SN_ChangeIdentityIsFixed;
DROP TRIGGER trg_SN_ChangeClosedIsFinal;
DROP TRIGGER trg_SN_ChangeStartsPending;
DROP TRIGGER trg_SN_ChangeNeedsApprover;
DROP TRIGGER trg_SN_ChangeAppliedNeedsApproved;
DROP TRIGGER trg_SN_CabObservationGateIsOfTrain;
DROP TRIGGER trg_SN_CabObservationIsEvidence;
DROP TRIGGER trg_SN_ChangeSwitchedOn;
DROP TRIGGER trg_Ws_GitHubInstallations_Update;
DROP TRIGGER trg_Ws_GitHubRepositories_Update;
DROP TRIGGER trg_Ws_GitHubPullRequests_Update;
DROP TRIGGER trg_Ws_GitHubTags_Update;
DROP TRIGGER trg_Ws_GitHubManifests_Update;
DROP TRIGGER trg_Ws_GitHubManifestItems_Update;
DROP TRIGGER trg_Ws_GitHubRepositories_Insert;
DROP TRIGGER trg_Ws_GitHubPullRequests_Insert;
DROP TRIGGER trg_Ws_GitHubTags_Insert;
DROP TRIGGER trg_Ws_GitHubManifests_Insert;
DROP TRIGGER trg_Ws_GitHubManifestItems_Insert;
DROP TRIGGER trg_GitHub_PullRequestIdentityIsFixed;
DROP TRIGGER trg_GitHub_ReadOnlyOnInsert;
DROP TRIGGER trg_GitHub_ReadOnlyOnUpdate;
DROP TRIGGER trg_GitHub_ManifestIsSnapshot;
DROP TRIGGER trg_GitHub_ManifestIsKept;
DROP TRIGGER trg_GitHub_ManifestItemIsSnapshot;
DROP TRIGGER trg_GitHub_ManifestItemIsKept;

-- >>> UPGRADE 028 (REOS-199, D45, D66): tenant model. TABLES. Delimited so a merge with another session's block is a paste. >>>
-- A Tenant sits above workspaces: a customer of the SaaS edition (workspaces stay the tenant's internal structure, D45). A self-hosted install has exactly one, 'default'.
-- TenantId is on Users, Workspaces and every table that carries WorkspaceId (the ROOT tables, 68 in all; each declares it as its last column, marked UPGRADE 028).
-- A child table (a gate, a step, a decision ...) has no TenantId of its own: it belongs to the tenant of its parent root, exactly as it belongs to its parent's workspace (Q-105b).
-- On SQLite the app's query filters and the triggers in the UPGRADE 028 TRIGGERS block keep a tenant from crossing; on Postgres the same tables get row-level security (tools/gen_pg_schema.py --rls, docs/TENANCY.md).
CREATE TABLE Tenants (
    Id TEXT PRIMARY KEY,                                  -- 'default' holds every install from before tenants (a documented exception to UUIDv7)
    Name TEXT NOT NULL CHECK (length(trim(Name)) BETWEEN 1 AND 100),
    Slug TEXT NOT NULL UNIQUE COLLATE NOCASE CHECK (length(Slug) BETWEEN 1 AND 40 AND Slug NOT GLOB '*[^a-z0-9-]*'),
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Suspended')),   -- a suspended tenant's people cannot sign in; its data is kept
    CreatedAt TEXT NOT NULL,
    Version INTEGER NOT NULL DEFAULT 1
);
-- The default tenant exists in every database: every workspace, user and root row written by raw SQL (fixtures, upgrades) lands in it through the column DEFAULT.
-- SQLite's 'now' here: there is no service clock at schema time.
INSERT INTO Tenants (Id, Name, Slug, CreatedAt) VALUES ('default', 'Default', 'default', strftime('%Y-%m-%dT%H:%M:%SZ','now'));
-- <<< UPGRADE 028 TABLES <<<

-- TenantId in place: every existing row takes the column DEFAULT, the default tenant.
ALTER TABLE Users ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE Workspaces ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE WorkspaceMembers ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE WorkspaceModules ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE Teams ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE Holidays ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE TrainTemplates ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE CommTemplateLibrary ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ReleaseTrains ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE FreezeWindows ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE SyncAlerts ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE WebhookDestinations ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE Notifications ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ImportJobs ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ExportJobs ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE IcsTokens ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ConnectorState ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE AuditEvents ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ReleaseTypes ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ReleaseVersions ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE Environments ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE Clients ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ReleaseClientDates ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE CatalogServices ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE IngestKeys ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ApiTokens ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE IdempotencyKeys ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE Deployments ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE MetricSamples ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE MetricRollups ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ThresholdBreaches ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE DeploymentControlActions ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ApprovalPolicies ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE Approvals ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE WebhookSubscriptions ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE WebhookDeliveries ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE WebhookDeliveryAttempts ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ChangeRequests ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE CabMeetings ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE AiActions ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE AiWorkspaceSettings ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE AiAllowancePeriods ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE AiUsageLedger ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE AiCreditPacks ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE EmailOutbox ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE EmailSuppressions ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE NotificationPreferences ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE CabMeetingSeries ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE InboundWebhookEndpoints ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE InboundWebhookDeliveries ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE JiraWritebackSettings ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE JiraWritebacks ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ExecDigestSettings ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ExecDigestRecipients ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ExecDigestSends ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ScheduledReports ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ScheduledReportRecipients ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ScheduledReportSends ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ServiceNowWritebackSettings ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ServiceNowChanges ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE ServiceNowCabObservations ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE GitHubInstallations ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE GitHubRepositories ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE GitHubPullRequests ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE GitHubTags ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE GitHubManifests ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);
ALTER TABLE GitHubManifestItems ADD COLUMN TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id);

-- Triggers: all of db/schema.sql's, verbatim, in file order.
CREATE TRIGGER trg_Audit_NoUpdate BEFORE UPDATE ON AuditEvents
WHEN NOT (OLD.Hash IS NULL AND NEW.Hash IS NOT NULL AND NEW.PrevHash IS NOT NULL
      AND NEW.Id IS OLD.Id AND NEW.OccurredAt IS OLD.OccurredAt AND NEW.ActorUserId IS OLD.ActorUserId AND NEW.ReleaseTrainId IS OLD.ReleaseTrainId
      AND NEW.EntityType IS OLD.EntityType AND NEW.EntityId IS OLD.EntityId AND NEW.Action IS OLD.Action AND NEW.BeforeJson IS OLD.BeforeJson
      AND NEW.AfterJson IS OLD.AfterJson AND NEW.WorkspaceId IS OLD.WorkspaceId)
BEGIN SELECT RAISE(ABORT, 'AuditEvents is append-only'); END;
CREATE TRIGGER trg_Audit_NoDelete BEFORE DELETE ON AuditEvents BEGIN SELECT RAISE(ABORT, 'AuditEvents is append-only'); END;
CREATE TRIGGER trg_GateTrans_NoUpdate BEFORE UPDATE ON GateTransitions BEGIN SELECT RAISE(ABORT, 'GateTransitions is append-only'); END;
CREATE TRIGGER trg_GateTrans_NoDelete BEFORE DELETE ON GateTransitions BEGIN SELECT RAISE(ABORT, 'GateTransitions is append-only'); END;
CREATE TRIGGER trg_Baseline_NoUpdate BEFORE UPDATE ON Baselines BEGIN SELECT RAISE(ABORT, 'Baselines are immutable'); END;
CREATE TRIGGER trg_Baseline_NoDelete BEFORE DELETE ON Baselines BEGIN SELECT RAISE(ABORT, 'Baselines are immutable'); END;
CREATE TRIGGER trg_GoNoGo_NoUpdate BEFORE UPDATE ON GoNoGoDecisions BEGIN SELECT RAISE(ABORT, 'Go/No-Go decisions are immutable'); END;
CREATE TRIGGER trg_GoNoGo_NoDelete BEFORE DELETE ON GoNoGoDecisions BEGIN SELECT RAISE(ABORT, 'Go/No-Go decisions are immutable'); END;
CREATE TRIGGER trg_Dispatch_NoUpdate BEFORE UPDATE ON CommDispatches BEGIN SELECT RAISE(ABORT, 'Dispatches are immutable'); END;
CREATE TRIGGER trg_Dispatch_NoDelete BEFORE DELETE ON CommDispatches BEGIN SELECT RAISE(ABORT, 'Dispatches are immutable'); END;
CREATE TRIGGER trg_Attachment_LockedNoDelete BEFORE DELETE ON Attachments WHEN OLD.IsLocked = 1
BEGIN SELECT RAISE(ABORT, 'Attachment is locked evidence'); END;
CREATE TRIGGER trg_Attachment_LockedNoUpdate BEFORE UPDATE ON Attachments WHEN OLD.IsLocked = 1
BEGIN SELECT RAISE(ABORT, 'Attachment is locked evidence'); END;
CREATE TRIGGER trg_Gate_Transition BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status <> OLD.Status AND NOT (
       (OLD.Status = 'Pending'    AND NEW.Status = 'InProgress')
    OR (OLD.Status = 'InProgress' AND NEW.Status IN ('Certified','Failed','Waived'))
    OR (OLD.Status = 'Failed'     AND NEW.Status = 'InProgress')
    OR (OLD.Status = 'Certified'  AND NEW.Status = 'InProgress')
)
BEGIN SELECT RAISE(ABORT, 'Illegal gate status transition'); END;
CREATE TRIGGER trg_Train_Transition BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus <> OLD.CurrentStatus AND NOT (
       (OLD.CurrentStatus = 'Planning'  AND NEW.CurrentStatus IN ('Gated','Aborted'))
    OR (OLD.CurrentStatus = 'Gated'     AND NEW.CurrentStatus IN ('Planning','Executing','Aborted'))
    OR (OLD.CurrentStatus = 'Executing' AND NEW.CurrentStatus IN ('Complete','Aborted'))
)
BEGIN SELECT RAISE(ABORT, 'Illegal train status transition'); END;
CREATE TRIGGER trg_Train_GateLockout BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus IN ('Gated','Executing','Complete') AND NEW.CurrentStatus <> OLD.CurrentStatus AND (
       (OLD.CurrentStatus = 'Planning'  AND NEW.CurrentStatus IN ('Gated','Aborted'))
    OR (OLD.CurrentStatus = 'Gated'     AND NEW.CurrentStatus IN ('Planning','Executing','Aborted'))
    OR (OLD.CurrentStatus = 'Executing' AND NEW.CurrentStatus IN ('Complete','Aborted')))
 AND EXISTS (
    SELECT 1 FROM StageGates g
    WHERE g.ReleaseTrainId = NEW.Id
      AND g.Status NOT IN ('Certified','Waived')
      AND (CASE g.RequiredBeforeStatus WHEN 'Gated' THEN 1 WHEN 'Executing' THEN 2 ELSE 3 END)
       <= (CASE NEW.CurrentStatus      WHEN 'Gated' THEN 1 WHEN 'Executing' THEN 2 ELSE 3 END)
 )
BEGIN SELECT RAISE(ABORT, 'Gate lockout: an uncertified gate blocks this transition'); END;
CREATE TRIGGER trg_Train_ExecutingRequiresGo BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus = 'Executing' AND OLD.CurrentStatus = 'Gated' AND NOT EXISTS (
    SELECT 1 FROM GoNoGoDecisions d WHERE d.ReleaseTrainId = NEW.Id AND d.Decision IN ('Go','GoWithConditions')
      AND d.DecidedAt = (SELECT max(DecidedAt) FROM GoNoGoDecisions WHERE ReleaseTrainId = NEW.Id))
BEGIN SELECT RAISE(ABORT, 'Executing requires a recorded Go decision'); END;
CREATE TRIGGER trg_Train_ExecutingNoExpiredConditions BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus = 'Executing' AND OLD.CurrentStatus = 'Gated' AND EXISTS (
    SELECT 1 FROM GoNoGoConditions c JOIN GoNoGoDecisions d ON d.Id = c.DecisionId
    WHERE d.ReleaseTrainId = NEW.Id AND c.ClosedAt IS NULL
      AND c.ExpiresAt <= COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')))
BEGIN SELECT RAISE(ABORT, 'A Go/No-Go condition expired without being closed'); END;
CREATE TRIGGER trg_Train_ExecutingRequiresBaseline BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus = 'Executing' AND OLD.CurrentStatus = 'Gated'
 AND NOT EXISTS (SELECT 1 FROM Baselines b WHERE b.ReleaseTrainId = NEW.Id)
BEGIN SELECT RAISE(ABORT, 'Executing requires a captured baseline'); END;
CREATE TRIGGER trg_Train_ExecutingRequiresRollback BEFORE UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus = 'Executing' AND OLD.CurrentStatus = 'Gated'
 AND NEW.RiskTier IN ('High','VeryHigh') AND NEW.RollbackRehearsedAt IS NULL
BEGIN SELECT RAISE(ABORT, 'High-risk train requires a rehearsed rollback'); END;
CREATE TRIGGER trg_Train_CompleteRequiresPir AFTER UPDATE OF CurrentStatus ON ReleaseTrains
WHEN NEW.CurrentStatus = 'Complete' AND NEW.CloseCode IN ('SuccessfulWithIssues','Unsuccessful')
 AND NOT EXISTS (SELECT 1 FROM PostImplementationReviews p WHERE p.ReleaseTrainId = NEW.Id)
BEGIN
    INSERT INTO PostImplementationReviews(Id, ReleaseTrainId, RequiredReason, Status)
    VALUES (lower(hex(randomblob(16))), NEW.Id, 'CloseCode=' || NEW.CloseCode, 'Required');
    INSERT INTO AuditEvents(OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, AfterJson, WorkspaceId, TenantId)
    VALUES (COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')), NEW.LastChangedByUserId, NEW.Id, 'PostImplementationReview',
            (SELECT Id FROM PostImplementationReviews WHERE ReleaseTrainId = NEW.Id),
            'AutoRequired', json_object('reason', 'CloseCode=' || NEW.CloseCode), NEW.WorkspaceId,
            (SELECT TenantId FROM Workspaces WHERE Id = NEW.WorkspaceId));
END;
CREATE TRIGGER trg_Gate_CertifyCapturesBaseline AFTER UPDATE OF Status ON StageGates
WHEN NEW.Status = 'Certified' AND OLD.Status <> 'Certified' AND NEW.GateName LIKE '%Freeze%'
 AND NOT EXISTS (SELECT 1 FROM Baselines b WHERE b.ReleaseTrainId = NEW.ReleaseTrainId)
BEGIN
    INSERT INTO Baselines(Id, ReleaseTrainId, CapturedAt, CapturedAtGateId, PlannedReleaseDate, SnapshotJson, CapturedByUserId)
    SELECT lower(hex(randomblob(16))), t.Id, NEW.CertifiedAt, NEW.Id, t.TargetReleaseDate,
           json_object(
             'products', (SELECT json_group_array(json_object('name',ProductName,'version',VersionTag)) FROM BundledProducts WHERE ReleaseTrainId = t.Id),
             'gates',    (SELECT json_group_array(json_object('name',GateName,'dueOn',DueOn)) FROM StageGates WHERE ReleaseTrainId = t.Id),
             'steps',    (SELECT json_group_array(json_object('code',StepCode,'plannedStart',PlannedStartAt,'plannedMin',PlannedDurationMin)) FROM RunbookSteps WHERE ReleaseTrainId = t.Id)
           ),
           NEW.CertifiedByUserId
    FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId;
    INSERT INTO AuditEvents(OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, WorkspaceId, TenantId)
    VALUES (COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')), NEW.CertifiedByUserId,
            NEW.ReleaseTrainId, 'Baseline', NEW.ReleaseTrainId, 'AutoCaptured', (SELECT WorkspaceId FROM ReleaseTrains WHERE Id = NEW.ReleaseTrainId),
            (SELECT w.TenantId FROM ReleaseTrains r JOIN Workspaces w ON w.Id = r.WorkspaceId WHERE r.Id = NEW.ReleaseTrainId));
END;
CREATE TRIGGER trg_Gate_RequireActor BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status <> OLD.Status AND NEW.LastChangedByUserId IS NULL
BEGIN SELECT RAISE(ABORT, 'Gate status change requires LastChangedByUserId'); END;
CREATE TRIGGER trg_Gate_LogTransition AFTER UPDATE OF Status ON StageGates
WHEN NEW.Status <> OLD.Status
BEGIN
    INSERT INTO GateTransitions(StageGateId, FromStatus, ToStatus, ActorUserId, OccurredAt)
    VALUES (NEW.Id, OLD.Status, NEW.Status, NEW.LastChangedByUserId, COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')));
END;
CREATE TRIGGER trg_Gate_CertifyRequiresTasks BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status = 'Certified' AND EXISTS (SELECT 1 FROM ChecklistTasks t WHERE t.StageGateId = NEW.Id AND t.IsCompleted = 0)
BEGIN SELECT RAISE(ABORT, 'Gate has open checklist tasks'); END;
CREATE TRIGGER trg_Gate_ComplianceNeedsTask BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status = 'Certified' AND NEW.GateClass = 'Compliance'
 AND NOT EXISTS (SELECT 1 FROM ChecklistTasks t WHERE t.StageGateId = NEW.Id)
BEGIN SELECT RAISE(ABORT, 'Compliance gate needs at least one task'); END;
CREATE TRIGGER trg_Gate_CertifyInOrder BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status IN ('Certified','Waived') AND EXISTS (
    SELECT 1 FROM StageGates p WHERE p.ReleaseTrainId = NEW.ReleaseTrainId
      AND p.SequenceOrder < NEW.SequenceOrder AND p.Status NOT IN ('Certified','Waived'))
BEGIN SELECT RAISE(ABORT, 'An earlier gate is not certified'); END;
CREATE TRIGGER trg_Gate_ComplianceCertifierRole BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status IN ('Certified','Waived') AND NEW.GateClass = 'Compliance' AND NEW.CertifiedByUserId IS NOT NULL
 AND COALESCE((SELECT m.Role FROM WorkspaceMembers m JOIN ReleaseTrains t ON t.WorkspaceId = m.WorkspaceId
               WHERE t.Id = NEW.ReleaseTrainId AND m.UserId = NEW.CertifiedByUserId), '') <> 'GovernanceOfficer'
BEGIN SELECT RAISE(ABORT, 'Compliance gates are certified by Governance Officers only'); END;
CREATE TRIGGER trg_Gate_CertifierNotTaskAuthor BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status = 'Certified' AND NEW.GateClass = 'Compliance'
 AND EXISTS (SELECT 1 FROM ChecklistTasks t WHERE t.StageGateId = NEW.Id AND t.CompletedByUserId = NEW.CertifiedByUserId)
BEGIN SELECT RAISE(ABORT, 'Segregation of duties: certifier completed a task in this gate'); END;
CREATE TRIGGER trg_Gate_WaiveRequiresApproval BEFORE UPDATE OF Status ON StageGates
WHEN NEW.Status = 'Waived' AND NOT EXISTS (
    SELECT 1 FROM GateWaivers w WHERE w.StageGateId = NEW.Id AND w.ApprovedByUserId IS NOT NULL)
BEGIN SELECT RAISE(ABORT, 'Waiver requires a second approver'); END;
CREATE TRIGGER trg_Gate_CertifyLocksEvidence AFTER UPDATE OF Status ON StageGates
WHEN NEW.Status IN ('Certified','Waived')
BEGIN
    UPDATE Attachments SET IsLocked = 1
     WHERE IsLocked = 0 AND ((EntityType = 'Gate' AND EntityId = NEW.Id)
        OR (EntityType = 'Task' AND EntityId IN (SELECT Id FROM ChecklistTasks WHERE StageGateId = NEW.Id)));
    INSERT INTO AuditEvents(OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, WorkspaceId, TenantId)
    SELECT COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')), NEW.LastChangedByUserId,
           NEW.ReleaseTrainId, 'StageGate', NEW.Id, 'EvidenceLocked', (SELECT WorkspaceId FROM ReleaseTrains WHERE Id = NEW.ReleaseTrainId),
           (SELECT w.TenantId FROM ReleaseTrains r JOIN Workspaces w ON w.Id = r.WorkspaceId WHERE r.Id = NEW.ReleaseTrainId)
    WHERE OLD.Status NOT IN ('Certified','Waived');
END;
CREATE TRIGGER trg_Waiver_ApproverRole BEFORE UPDATE OF ApprovedByUserId ON GateWaivers
WHEN NEW.ApprovedByUserId IS NOT NULL
 AND COALESCE((SELECT m.Role FROM WorkspaceMembers m JOIN ReleaseTrains t ON t.WorkspaceId = m.WorkspaceId JOIN StageGates g ON g.ReleaseTrainId = t.Id
               WHERE g.Id = NEW.StageGateId AND m.UserId = NEW.ApprovedByUserId), '') <> 'GovernanceOfficer'
BEGIN SELECT RAISE(ABORT, 'Waivers are approved by a Governance Officer'); END;
CREATE TRIGGER trg_Waiver_ApproverRoleInsert BEFORE INSERT ON GateWaivers
WHEN NEW.ApprovedByUserId IS NOT NULL
 AND COALESCE((SELECT m.Role FROM WorkspaceMembers m JOIN ReleaseTrains t ON t.WorkspaceId = m.WorkspaceId JOIN StageGates g ON g.ReleaseTrainId = t.Id
               WHERE g.Id = NEW.StageGateId AND m.UserId = NEW.ApprovedByUserId), '') <> 'GovernanceOfficer'
BEGIN SELECT RAISE(ABORT, 'Waivers are approved by a Governance Officer'); END;
CREATE TRIGGER trg_Waiver_DeclineRole BEFORE UPDATE OF DeclinedByUserId ON GateWaivers
WHEN NEW.DeclinedByUserId IS NOT NULL
 AND COALESCE((SELECT m.Role FROM WorkspaceMembers m JOIN ReleaseTrains t ON t.WorkspaceId = m.WorkspaceId JOIN StageGates g ON g.ReleaseTrainId = t.Id
               WHERE g.Id = NEW.StageGateId AND m.UserId = NEW.DeclinedByUserId), '') <> 'GovernanceOfficer'
BEGIN SELECT RAISE(ABORT, 'Waivers are declined by a Governance Officer'); END;
CREATE TRIGGER trg_Waiver_DeclineDistinct BEFORE UPDATE OF DeclinedByUserId ON GateWaivers
WHEN NEW.DeclinedByUserId IS NOT NULL AND NEW.DeclinedByUserId = NEW.RequestedByUserId
BEGIN SELECT RAISE(ABORT, 'A waiver needs two distinct people: the requester cannot decline it'); END;
CREATE TRIGGER trg_Waiver_ApprovedOrDeclined BEFORE UPDATE OF ApprovedByUserId, DeclinedByUserId ON GateWaivers
WHEN (NEW.ApprovedByUserId IS NOT NULL AND NEW.DeclinedByUserId IS NOT NULL) OR (OLD.DeclinedAt IS NOT NULL AND NEW.ApprovedByUserId IS NOT NULL)
BEGIN SELECT RAISE(ABORT, 'A waiver is approved or declined, not both'); END;
CREATE TRIGGER trg_Override_NoUpdate BEFORE UPDATE ON FreezeOverrides
BEGIN SELECT RAISE(ABORT, 'Freeze overrides are immutable; renew with a new row'); END;
CREATE TRIGGER trg_Override_NoDelete BEFORE DELETE ON FreezeOverrides
BEGIN SELECT RAISE(ABORT, 'Freeze overrides are immutable; renew with a new row'); END;
CREATE TRIGGER trg_Override_ApproverRole BEFORE INSERT ON FreezeOverrides
WHEN COALESCE((SELECT m.Role FROM WorkspaceMembers m JOIN ReleaseTrains t ON t.WorkspaceId = m.WorkspaceId
               WHERE t.Id = NEW.ReleaseTrainId AND m.UserId = NEW.ApprovedByUserId), '') NOT IN ('ReleaseManager','GovernanceOfficer')
BEGIN SELECT RAISE(ABORT, 'Freeze overrides are approved by a Release Manager or Governance Officer'); END;
CREATE TRIGGER trg_Task_ReopenDecertifies AFTER UPDATE OF IsCompleted ON ChecklistTasks
WHEN OLD.IsCompleted = 1 AND NEW.IsCompleted = 0
BEGIN
    INSERT INTO AuditEvents(OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, WorkspaceId, TenantId)
    SELECT COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')), NEW.LastChangedByUserId,
           g.ReleaseTrainId, 'StageGate', g.Id, 'Decertified', (SELECT WorkspaceId FROM ReleaseTrains WHERE Id = g.ReleaseTrainId),
           (SELECT w.TenantId FROM ReleaseTrains r JOIN Workspaces w ON w.Id = r.WorkspaceId WHERE r.Id = g.ReleaseTrainId)
      FROM StageGates g WHERE g.Id = NEW.StageGateId AND g.Status = 'Certified';
    UPDATE StageGates SET Status = 'InProgress', CertifiedByUserId = NULL, CertifiedAt = NULL,
           LastChangedByUserId = NEW.LastChangedByUserId, LastChangedAt = NEW.LastChangedAt, Version = Version + 1
     WHERE Id = NEW.StageGateId AND Status = 'Certified';
END;
CREATE TRIGGER trg_Task_InsertDecertifies AFTER INSERT ON ChecklistTasks
WHEN NEW.IsCompleted = 0
BEGIN
    INSERT INTO AuditEvents(OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, WorkspaceId, TenantId)
    SELECT COALESCE(NEW.LastChangedAt, strftime('%Y-%m-%dT%H:%M:%SZ','now')), NEW.LastChangedByUserId,
           g.ReleaseTrainId, 'StageGate', g.Id, 'Decertified', (SELECT WorkspaceId FROM ReleaseTrains WHERE Id = g.ReleaseTrainId),
           (SELECT w.TenantId FROM ReleaseTrains r JOIN Workspaces w ON w.Id = r.WorkspaceId WHERE r.Id = g.ReleaseTrainId)
      FROM StageGates g WHERE g.Id = NEW.StageGateId AND g.Status = 'Certified';
    UPDATE StageGates SET Status = 'InProgress', CertifiedByUserId = NULL, CertifiedAt = NULL,
           LastChangedByUserId = NEW.LastChangedByUserId, LastChangedAt = NEW.LastChangedAt, Version = Version + 1
     WHERE Id = NEW.StageGateId AND Status = 'Certified';
END;
CREATE TRIGGER trg_Run_LiveRequiresExecuting BEFORE INSERT ON RunbookRuns
WHEN NEW.Mode = 'Live' AND (SELECT CurrentStatus FROM ReleaseTrains WHERE Id = NEW.ReleaseTrainId) <> 'Executing'
BEGIN SELECT RAISE(ABORT, 'Live run requires the train to be Executing'); END;
CREATE TRIGGER trg_Step_DependenciesDone BEFORE UPDATE OF Status ON StepExecutions
WHEN NEW.Status = 'Running' AND EXISTS (
    SELECT 1 FROM StepDependencies d
    LEFT JOIN StepExecutions e ON e.StepId = d.DependsOnStepId AND e.RunId = NEW.RunId
    WHERE d.StepId = NEW.StepId AND COALESCE(e.Status,'Scheduled') NOT IN ('Done','Skipped'))
BEGIN SELECT RAISE(ABORT, 'Dependency not complete'); END;
CREATE TRIGGER trg_Step_FreezeLockout BEFORE UPDATE OF Status ON StepExecutions
WHEN NEW.Status = 'Running'
 AND (SELECT Mode FROM RunbookRuns WHERE Id = NEW.RunId) = 'Live'
 AND (SELECT Section FROM RunbookSteps WHERE Id = NEW.StepId) = 'Deploy'
 AND EXISTS (
    SELECT 1 FROM FreezeWindows f
    JOIN RunbookSteps s ON s.Id = NEW.StepId
    LEFT JOIN BundledProducts p ON p.Id = s.BundledProductId
    WHERE f.Kind = 'Freeze'
      AND f.WorkspaceId = (SELECT WorkspaceId FROM ReleaseTrains WHERE Id = s.ReleaseTrainId)   -- another workspace's freeze never applies
      AND NEW.ActualStartAt >= f.StartsAt AND NEW.ActualStartAt < f.EndsAt
      AND (f.ProductPattern IS NULL OR (p.ProductName IS NOT NULL AND p.ProductName GLOB f.ProductPattern))
      AND NOT EXISTS (
          SELECT 1 FROM FreezeOverrides o
          WHERE o.FreezeWindowId = f.Id AND o.ReleaseTrainId = s.ReleaseTrainId AND o.ExpiresAt > NEW.ActualStartAt))
BEGIN SELECT RAISE(ABORT, 'Freeze window: no valid override for this train'); END;
CREATE TRIGGER trg_Condition_RequiresConditionalGo BEFORE INSERT ON GoNoGoConditions
WHEN (SELECT Decision FROM GoNoGoDecisions WHERE Id = NEW.DecisionId) <> 'GoWithConditions'
BEGIN SELECT RAISE(ABORT, 'Conditions belong to a GoWithConditions decision'); END;
CREATE TRIGGER trg_Import_NoCommitWithErrors BEFORE UPDATE OF Status ON ImportJobs
WHEN NEW.Status = 'Committed' AND NEW.ErrorCount > 0
BEGIN SELECT RAISE(ABORT, 'Import has row errors; fix the file and re-preview'); END;
CREATE TRIGGER trg_Train_KeyImmutable BEFORE UPDATE OF ReleaseKey ON ReleaseTrains WHEN OLD.ReleaseKey IS NOT NULL AND NEW.ReleaseKey IS NOT OLD.ReleaseKey
BEGIN SELECT RAISE(ABORT, 'A release key never changes'); END;
CREATE TRIGGER trg_Train_AssignKey AFTER INSERT ON ReleaseTrains WHEN NEW.ReleaseKey IS NULL
BEGIN
    UPDATE Workspaces SET NextKeyNumber = NextKeyNumber + 1 WHERE Id = NEW.WorkspaceId;
    UPDATE ReleaseTrains SET ReleaseKey = (SELECT KeyPrefix || '-' || (NextKeyNumber - 1) FROM Workspaces WHERE Id = NEW.WorkspaceId) WHERE Id = NEW.Id;
END;
CREATE TRIGGER trg_Train_TypeRules_Insert BEFORE INSERT ON ReleaseTrains
BEGIN
    SELECT RAISE(ABORT, 'A release needs a release type')
     WHERE NEW.ReleaseTypeId IS NULL AND EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'A release in a version needs a release type') WHERE NEW.ReleaseVersionId IS NOT NULL AND NEW.ReleaseTypeId IS NULL;
    SELECT RAISE(ABORT, 'Only a Beta release carries a Beta number')
     WHERE NEW.BetaNumber IS NOT NULL AND NOT EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.IsBeta = 1);
    SELECT RAISE(ABORT, 'A Beta release needs its number, 1 to 3')
     WHERE NEW.BetaNumber IS NULL AND EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.IsBeta = 1);
END;
CREATE TRIGGER trg_Train_TypeRules_Update BEFORE UPDATE OF ReleaseTypeId, BetaNumber, ReleaseVersionId ON ReleaseTrains
BEGIN
    SELECT RAISE(ABORT, 'A release cannot lose its release type') WHERE NEW.ReleaseTypeId IS NULL AND OLD.ReleaseTypeId IS NOT NULL;
    SELECT RAISE(ABORT, 'A release in a version needs a release type') WHERE NEW.ReleaseVersionId IS NOT NULL AND NEW.ReleaseTypeId IS NULL;
    SELECT RAISE(ABORT, 'Only a Beta release carries a Beta number')
     WHERE NEW.BetaNumber IS NOT NULL AND NOT EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.IsBeta = 1);
    SELECT RAISE(ABORT, 'A Beta release needs its number, 1 to 3')
     WHERE NEW.BetaNumber IS NULL AND EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.IsBeta = 1);
END;
CREATE TRIGGER trg_ReleaseType_BetaFlagLocked BEFORE UPDATE OF IsBeta ON ReleaseTypes WHEN NEW.IsBeta <> OLD.IsBeta
BEGIN
    SELECT RAISE(ABORT, 'A release type that releases use cannot become or stop being a Beta type')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.ReleaseTypeId = OLD.Id);
END;
CREATE TRIGGER trg_Client_SegmentRules_Insert BEFORE INSERT ON Clients
BEGIN
    SELECT RAISE(ABORT, 'Only an On-Demand client has a CERT environment') WHERE NEW.Segment = 'Standard' AND NEW.CertEnvironmentId IS NOT NULL;
    SELECT RAISE(ABORT, 'An On-Demand client needs a CERT environment') WHERE NEW.Segment = 'OnDemand' AND NEW.CertEnvironmentId IS NULL;
END;
CREATE TRIGGER trg_Client_SegmentRules_Update BEFORE UPDATE OF Segment, CertEnvironmentId ON Clients
BEGIN
    SELECT RAISE(ABORT, 'Only an On-Demand client has a CERT environment') WHERE NEW.Segment = 'Standard' AND NEW.CertEnvironmentId IS NOT NULL;
    SELECT RAISE(ABORT, 'An On-Demand client needs a CERT environment') WHERE NEW.Segment = 'OnDemand' AND NEW.CertEnvironmentId IS NULL;
END;
CREATE TRIGGER trg_ClientDate_Rules_Insert BEFORE INSERT ON ReleaseClientDates
BEGIN
    SELECT RAISE(ABORT, 'Only an On-Demand client has its own date on a release')
     WHERE EXISTS (SELECT 1 FROM Clients c WHERE c.Id = NEW.ClientId AND c.Segment <> 'OnDemand');
END;
CREATE TRIGGER trg_ClientDate_Rules_Update BEFORE UPDATE OF ReleaseTrainId, ClientId ON ReleaseClientDates
BEGIN
    SELECT RAISE(ABORT, 'A client date keeps its release and client') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.ClientId IS NOT OLD.ClientId;
END;
CREATE TRIGGER trg_Deployment_Transition BEFORE UPDATE OF State ON Deployments WHEN NEW.State <> OLD.State
BEGIN
    SELECT RAISE(ABORT, 'Illegal deployment state transition')
     WHERE NOT ((OLD.State = 'Queued' AND NEW.State IN ('Running','Failed'))
             OR (OLD.State = 'Running' AND NEW.State IN ('Paused','Successful','Failed','RolledBack'))
             OR (OLD.State = 'Paused' AND NEW.State IN ('Running','Failed','RolledBack'))
             OR (OLD.State IN ('Successful','Failed') AND NEW.State = 'RolledBack'));
END;
CREATE TRIGGER trg_DeploymentEvent_NoUpdate BEFORE UPDATE ON DeploymentEvents BEGIN SELECT RAISE(ABORT, 'DeploymentEvents is append-only'); END;
CREATE TRIGGER trg_Step_RunPaused BEFORE UPDATE OF Status ON StepExecutions
WHEN NEW.Status = 'Running' AND (SELECT PausedAt FROM RunbookRuns WHERE Id = NEW.RunId) IS NOT NULL
BEGIN SELECT RAISE(ABORT, 'The run is paused: no step can start until it is resumed'); END;
CREATE TRIGGER trg_Approval_ApprovedNeedsAll BEFORE UPDATE OF Status ON Approvals
WHEN NEW.Status = 'Approved' AND (NOT EXISTS (SELECT 1 FROM ApprovalDecisions d WHERE d.ApprovalId = NEW.Id)
                               OR EXISTS (SELECT 1 FROM ApprovalDecisions d WHERE d.ApprovalId = NEW.Id AND d.Decision IS NOT 'Approved'))
BEGIN SELECT RAISE(ABORT, 'Every required approver must approve first'); END;
CREATE TRIGGER trg_Approval_Final BEFORE UPDATE OF Status ON Approvals
WHEN OLD.Status IN ('Approved','Cancelled') AND NEW.Status <> OLD.Status
BEGIN SELECT RAISE(ABORT, 'An approved or cancelled approval is final'); END;
CREATE TRIGGER trg_ApprovalDecision_ApprovalOpen BEFORE UPDATE ON ApprovalDecisions
WHEN (SELECT Status FROM Approvals WHERE Id = NEW.ApprovalId) IN ('Approved','Cancelled')
BEGIN SELECT RAISE(ABORT, 'The approval is closed'); END;
CREATE TRIGGER trg_ApprovalDecision_Final BEFORE UPDATE OF Decision ON ApprovalDecisions
WHEN OLD.Decision IS NOT NULL AND NEW.Decision IS NOT NULL
BEGIN SELECT RAISE(ABORT, 'A decision is final; the requester resubmits the approval for a new round'); END;
CREATE TRIGGER trg_ApprovalDecision_Eligible BEFORE UPDATE OF Decision ON ApprovalDecisions
WHEN NEW.Decision IS NOT NULL
BEGIN
    SELECT RAISE(ABORT, 'Not an eligible approver for this seat')
     WHERE NOT EXISTS (
        SELECT 1 FROM Approvals a JOIN ReleaseTrains t ON t.Id = a.ReleaseTrainId
         WHERE a.Id = NEW.ApprovalId
           AND EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.WorkspaceId = a.WorkspaceId AND m.UserId = NEW.DecidedByUserId)
           AND ((NEW.EligibleKind = 'ReleaseOwner' AND t.OwnerUserId = NEW.DecidedByUserId)
             OR (NEW.EligibleKind = 'WorkspaceRole' AND EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.WorkspaceId = a.WorkspaceId AND m.UserId = NEW.DecidedByUserId AND m.Role = NEW.EligibleValue))
             OR (NEW.EligibleKind = 'Team' AND EXISTS (SELECT 1 FROM TeamMembers tm WHERE tm.TeamId = NEW.EligibleValue AND tm.UserId = NEW.DecidedByUserId))));
END;
CREATE TRIGGER trg_ApprovalDecision_Separation BEFORE UPDATE OF Decision ON ApprovalDecisions
WHEN NEW.Decision = 'Approved'
BEGIN
    SELECT RAISE(ABORT, 'Separation of duties: you cannot approve a change you requested')
     WHERE EXISTS (SELECT 1 FROM Approvals a WHERE a.Id = NEW.ApprovalId AND a.RequestedByUserId = NEW.DecidedByUserId);
    SELECT RAISE(ABORT, 'Separation of duties: on a Production change the release owner approves only the release owner seat')
     WHERE NEW.EligibleKind <> 'ReleaseOwner'
       AND EXISTS (SELECT 1 FROM Approvals a JOIN ReleaseTrains t ON t.Id = a.ReleaseTrainId JOIN Environments e ON e.Id = a.EnvironmentId
                    WHERE a.Id = NEW.ApprovalId AND e.Kind = 'Production' AND t.OwnerUserId = NEW.DecidedByUserId);
    SELECT RAISE(ABORT, 'Separation of duties: one person cannot hold two seats on a Production change')
     WHERE EXISTS (SELECT 1 FROM ApprovalDecisions d JOIN Approvals a ON a.Id = d.ApprovalId JOIN Environments e ON e.Id = a.EnvironmentId
                    WHERE d.ApprovalId = NEW.ApprovalId AND d.Id <> NEW.Id AND d.Decision = 'Approved' AND d.DecidedByUserId = NEW.DecidedByUserId AND e.Kind = 'Production');
END;
CREATE TRIGGER trg_Ws_Holidays_Update BEFORE UPDATE OF WorkspaceId ON Holidays WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_TrainTemplates_Update BEFORE UPDATE OF WorkspaceId, SupersedesTemplateId ON TrainTemplates
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The previous version belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.SupersedesTemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CommTemplateLibrary_Update BEFORE UPDATE OF WorkspaceId ON CommTemplateLibrary WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_FreezeWindows_Update BEFORE UPDATE OF WorkspaceId ON FreezeWindows WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_WebhookDestinations_Update BEFORE UPDATE OF WorkspaceId ON WebhookDestinations WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_Notifications_Update BEFORE UPDATE OF WorkspaceId ON Notifications WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_IcsTokens_Update BEFORE UPDATE OF WorkspaceId ON IcsTokens WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ConnectorState_Update BEFORE UPDATE OF WorkspaceId ON ConnectorState WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ReleaseTrains_Insert BEFORE INSERT ON ReleaseTrains
BEGIN
    SELECT RAISE(ABORT, 'The template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.TemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The cloned-from train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ClonedFromTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The owner is not a member of this workspace')
     WHERE NEW.OwnerUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The on-call person is not a member of this workspace')
     WHERE NEW.OnCallUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OnCallUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The owning team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The on-call team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OnCallTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The release type belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The version belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseVersions x WHERE x.Id = NEW.ReleaseVersionId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ReleaseTrains_Update BEFORE UPDATE OF WorkspaceId, TemplateId, ClonedFromTrainId, OwnerUserId, OwnerTeamId, OnCallUserId, OnCallTeamId, ReleaseTypeId, ReleaseVersionId ON ReleaseTrains
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.TemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The cloned-from train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ClonedFromTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The owner is not a member of this workspace')
     WHERE NEW.OwnerUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The on-call person is not a member of this workspace')
     WHERE NEW.OnCallUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OnCallUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The owning team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The on-call team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OnCallTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The release type belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTypes x WHERE x.Id = NEW.ReleaseTypeId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The version belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseVersions x WHERE x.Id = NEW.ReleaseVersionId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Teams_Insert BEFORE INSERT ON Teams
BEGIN
    SELECT RAISE(ABORT, 'The webhook destination belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDestinations x WHERE x.Id = NEW.WebhookDestinationId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Teams_Update BEFORE UPDATE OF WorkspaceId, WebhookDestinationId ON Teams
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The webhook destination belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDestinations x WHERE x.Id = NEW.WebhookDestinationId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_SyncAlerts_Insert BEFORE INSERT ON SyncAlerts
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_SyncAlerts_Update BEFORE UPDATE OF WorkspaceId, ReleaseTrainId ON SyncAlerts
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ImportJobs_Insert BEFORE INSERT ON ImportJobs
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ImportJobs_Update BEFORE UPDATE OF WorkspaceId, ReleaseTrainId ON ImportJobs
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ExportJobs_Insert BEFORE INSERT ON ExportJobs
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ExportJobs_Update BEFORE UPDATE OF WorkspaceId, ReleaseTrainId ON ExportJobs
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_AuditEvents_Insert BEFORE INSERT ON AuditEvents
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateGates_Insert BEFORE INSERT ON TemplateGates
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateGates_Update BEFORE UPDATE OF TemplateId, OwnerTeamId ON TemplateGates
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateSteps_Insert BEFORE INSERT ON TemplateSteps
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateSteps_Update BEFORE UPDATE OF TemplateId, OwnerTeamId ON TemplateSteps
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateCommSchedule_Insert BEFORE INSERT ON TemplateCommSchedule
BEGIN
    SELECT RAISE(ABORT, 'The library template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CommTemplateLibrary x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.LibraryTemplateId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateCommSchedule_Update BEFORE UPDATE OF TemplateId, LibraryTemplateId ON TemplateCommSchedule
BEGIN
    SELECT RAISE(ABORT, 'The library template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CommTemplateLibrary x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.LibraryTemplateId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TrainTemplates_Insert BEFORE INSERT ON TrainTemplates
BEGIN
    SELECT RAISE(ABORT, 'The previous version belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.SupersedesTemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateTasks_Insert BEFORE INSERT ON TemplateTasks
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The gate belongs to another template')
     WHERE EXISTS (SELECT 1 FROM TemplateGates x WHERE x.Id = NEW.TemplateGateId AND x.TemplateId IS NOT NEW.TemplateId);
END;
CREATE TRIGGER trg_Ws_TemplateTasks_Update BEFORE UPDATE OF TemplateId, TemplateGateId, OwnerTeamId ON TemplateTasks
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The gate belongs to another template')
     WHERE EXISTS (SELECT 1 FROM TemplateGates x WHERE x.Id = NEW.TemplateGateId AND x.TemplateId IS NOT NEW.TemplateId);
END;
CREATE TRIGGER trg_Ws_TemplateMilestones_Insert BEFORE INSERT ON TemplateMilestones
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TemplateMilestones_Update BEFORE UPDATE OF TemplateId, OwnerTeamId ON TemplateMilestones
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN TrainTemplates p ON p.Id = NEW.TemplateId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_StageGates_Insert BEFORE INSERT ON StageGates
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_StageGates_Update BEFORE UPDATE OF ReleaseTrainId, OwnerTeamId ON StageGates
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_RunbookSteps_Insert BEFORE INSERT ON RunbookSteps
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_RunbookSteps_Update BEFORE UPDATE OF ReleaseTrainId, OwnerTeamId, BundledProductId ON RunbookSteps
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_TrainMilestones_Insert BEFORE INSERT ON TrainMilestones
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TrainMilestones_Update BEFORE UPDATE OF ReleaseTrainId, OwnerTeamId ON TrainMilestones
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Blockers_Insert BEFORE INSERT ON Blockers
BEGIN
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The gate belongs to another train')
     WHERE EXISTS (SELECT 1 FROM StageGates x WHERE x.Id = NEW.StageGateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_Blockers_Update BEFORE UPDATE OF ReleaseTrainId, BundledProductId, StageGateId ON Blockers
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The gate belongs to another train')
     WHERE EXISTS (SELECT 1 FROM StageGates x WHERE x.Id = NEW.StageGateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_CommTemplates_Insert BEFORE INSERT ON CommTemplates
BEGIN
    SELECT RAISE(ABORT, 'The library template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CommTemplateLibrary x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.LibraryTemplateId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The gate belongs to another train')
     WHERE EXISTS (SELECT 1 FROM StageGates x WHERE x.Id = NEW.StageGateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_CommTemplates_Update BEFORE UPDATE OF ReleaseTrainId, LibraryTemplateId, StageGateId ON CommTemplates
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The library template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CommTemplateLibrary x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.LibraryTemplateId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The gate belongs to another train')
     WHERE EXISTS (SELECT 1 FROM StageGates x WHERE x.Id = NEW.StageGateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_CommSchedule_Insert BEFORE INSERT ON CommSchedule
BEGIN
    SELECT RAISE(ABORT, 'The communication template belongs to another train')
     WHERE EXISTS (SELECT 1 FROM CommTemplates x WHERE x.Id = NEW.CommTemplateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The dispatch belongs to another train')
     WHERE EXISTS (SELECT 1 FROM CommDispatches x JOIN CommTemplates c ON c.Id = x.CommTemplateId
                    WHERE x.Id = NEW.DispatchId AND c.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_CommSchedule_Update BEFORE UPDATE OF ReleaseTrainId, CommTemplateId, DispatchId ON CommSchedule
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The communication template belongs to another train')
     WHERE EXISTS (SELECT 1 FROM CommTemplates x WHERE x.Id = NEW.CommTemplateId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The dispatch belongs to another train')
     WHERE EXISTS (SELECT 1 FROM CommDispatches x JOIN CommTemplates c ON c.Id = x.CommTemplateId
                    WHERE x.Id = NEW.DispatchId AND c.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_BundledProducts_Update BEFORE UPDATE OF ReleaseTrainId, CatalogServiceId ON BundledProducts
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The catalog service belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CatalogServices x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId WHERE x.Id = NEW.CatalogServiceId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_RunbookRuns_Update BEFORE UPDATE OF ReleaseTrainId ON RunbookRuns WHEN NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another train'); END;
CREATE TRIGGER trg_Ws_ChecklistTasks_Insert BEFORE INSERT ON ChecklistTasks
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN StageGates g ON g.Id = NEW.StageGateId JOIN ReleaseTrains p ON p.Id = g.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x JOIN StageGates g ON g.Id = NEW.StageGateId
                    WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT g.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_ChecklistTasks_Update BEFORE UPDATE OF StageGateId, OwnerTeamId, BundledProductId ON ChecklistTasks
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train')
     WHERE EXISTS (SELECT 1 FROM StageGates x JOIN StageGates o ON o.Id = OLD.StageGateId
                    WHERE x.Id = NEW.StageGateId AND x.ReleaseTrainId IS NOT o.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x JOIN StageGates g ON g.Id = NEW.StageGateId JOIN ReleaseTrains p ON p.Id = g.ReleaseTrainId
                    WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT p.WorkspaceId);
    SELECT RAISE(ABORT, 'The product belongs to another train')
     WHERE EXISTS (SELECT 1 FROM BundledProducts x JOIN StageGates g ON g.Id = NEW.StageGateId
                    WHERE x.Id = NEW.BundledProductId AND x.ReleaseTrainId IS NOT g.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_StepExecutions_Insert BEFORE INSERT ON StepExecutions
BEGIN
    SELECT RAISE(ABORT, 'The step belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookSteps x JOIN RunbookRuns r ON r.Id = NEW.RunId
                    WHERE x.Id = NEW.StepId AND x.ReleaseTrainId IS NOT r.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_StepExecutions_Update BEFORE UPDATE OF RunId, StepId ON StepExecutions
BEGIN
    SELECT RAISE(ABORT, 'The step belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookSteps x JOIN RunbookRuns r ON r.Id = NEW.RunId
                    WHERE x.Id = NEW.StepId AND x.ReleaseTrainId IS NOT r.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_StepDependencies_Insert BEFORE INSERT ON StepDependencies
BEGIN
    SELECT RAISE(ABORT, 'The step belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookSteps x JOIN RunbookSteps s ON s.Id = NEW.StepId
                    WHERE x.Id = NEW.DependsOnStepId AND x.ReleaseTrainId IS NOT s.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_StepDependencies_Update BEFORE UPDATE OF StepId, DependsOnStepId ON StepDependencies
BEGIN
    SELECT RAISE(ABORT, 'The step belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookSteps x JOIN RunbookSteps s ON s.Id = NEW.StepId
                    WHERE x.Id = NEW.DependsOnStepId AND x.ReleaseTrainId IS NOT s.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_CommDispatches_Insert BEFORE INSERT ON CommDispatches
BEGIN
    SELECT RAISE(ABORT, 'The webhook destination belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDestinations x JOIN CommTemplates c ON c.Id = NEW.CommTemplateId JOIN ReleaseTrains p ON p.Id = c.ReleaseTrainId
                    WHERE x.Id = NEW.WebhookDestinationId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_FreezeOverrides_Insert BEFORE INSERT ON FreezeOverrides
BEGIN
    SELECT RAISE(ABORT, 'The freeze window belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM FreezeWindows x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId
                    WHERE x.Id = NEW.FreezeWindowId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_MetricSnapshots_Insert BEFORE INSERT ON MetricSnapshots
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x JOIN ExportJobs p ON p.Id = NEW.ExportJobId
                    WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_MetricSnapshots_Update BEFORE UPDATE OF ExportJobId, ReleaseTrainId ON MetricSnapshots
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x JOIN ExportJobs p ON p.Id = NEW.ExportJobId
                    WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ReleaseTypes_Insert BEFORE INSERT ON ReleaseTypes
BEGIN
    SELECT RAISE(ABORT, 'The template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.DefaultTemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ReleaseTypes_Update BEFORE UPDATE OF WorkspaceId, DefaultTemplateId ON ReleaseTypes
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The template belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainTemplates x WHERE x.Id = NEW.DefaultTemplateId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ReleaseVersions_Update BEFORE UPDATE OF WorkspaceId ON ReleaseVersions
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_Environments_Insert BEFORE INSERT ON Environments
BEGIN
    SELECT RAISE(ABORT, 'The webhook destination belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDestinations x WHERE x.Id = NEW.ControlWebhookDestinationId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Environments_Update BEFORE UPDATE OF WorkspaceId, ControlWebhookDestinationId ON Environments
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The webhook destination belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDestinations x WHERE x.Id = NEW.ControlWebhookDestinationId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Clients_Insert BEFORE INSERT ON Clients
BEGIN
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x WHERE x.Id = NEW.CertEnvironmentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Clients_Update BEFORE UPDATE OF WorkspaceId, CertEnvironmentId ON Clients
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x WHERE x.Id = NEW.CertEnvironmentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ReleaseClientDates_Insert BEFORE INSERT ON ReleaseClientDates
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The client belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Clients x WHERE x.Id = NEW.ClientId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ReleaseClientDates_Update BEFORE UPDATE OF WorkspaceId ON ReleaseClientDates
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
END;
CREATE TRIGGER trg_Ws_CatalogServices_Insert BEFORE INSERT ON CatalogServices
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CatalogServices_Update BEFORE UPDATE OF WorkspaceId, OwnerTeamId ON CatalogServices
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Teams x WHERE x.Id = NEW.OwnerTeamId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_IngestKeys_Update BEFORE UPDATE OF WorkspaceId ON IngestKeys WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ApiTokens_Insert BEFORE INSERT ON ApiTokens
BEGIN
    SELECT RAISE(ABORT, 'The token owner is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ApiTokens_Update BEFORE UPDATE OF WorkspaceId, OwnerUserId ON ApiTokens
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The token owner is not a member of this workspace')
     WHERE NEW.OwnerUserId IS NOT OLD.OwnerUserId AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_IdempotencyKeys_Insert BEFORE INSERT ON IdempotencyKeys
BEGIN
    SELECT RAISE(ABORT, 'The token belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ApiTokens x WHERE x.Id = NEW.ApiTokenId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_IdempotencyKeys_Update BEFORE UPDATE OF WorkspaceId, ApiTokenId ON IdempotencyKeys WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.ApiTokenId IS NOT OLD.ApiTokenId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_TrainEnvironments_Insert BEFORE INSERT ON TrainEnvironments
BEGIN
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId WHERE x.Id = NEW.EnvironmentId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_TrainEnvironments_Update BEFORE UPDATE OF ReleaseTrainId, EnvironmentId ON TrainEnvironments
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another train') WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId;
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId WHERE x.Id = NEW.EnvironmentId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_BundledProducts_Insert BEFORE INSERT ON BundledProducts
BEGIN
    SELECT RAISE(ABORT, 'The catalog service belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CatalogServices x JOIN ReleaseTrains p ON p.Id = NEW.ReleaseTrainId WHERE x.Id = NEW.CatalogServiceId AND x.WorkspaceId IS NOT p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Deployments_Insert BEFORE INSERT ON Deployments
BEGIN
    SELECT RAISE(ABORT, 'The service belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM CatalogServices x WHERE x.Id = NEW.CatalogServiceId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x WHERE x.Id = NEW.EnvironmentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The ingest key belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM IngestKeys x WHERE x.Id = NEW.IngestKeyId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The run belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookRuns x WHERE x.Id = NEW.RunId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_Deployments_Update BEFORE UPDATE OF WorkspaceId, ExternalId, CatalogServiceId, EnvironmentId, ReleaseTrainId, RunId ON Deployments
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'A deployment keeps its external id, service and environment')
     WHERE NEW.ExternalId IS NOT OLD.ExternalId OR NEW.CatalogServiceId IS NOT OLD.CatalogServiceId OR NEW.EnvironmentId IS NOT OLD.EnvironmentId;
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The run belongs to another train')
     WHERE EXISTS (SELECT 1 FROM RunbookRuns x WHERE x.Id = NEW.RunId AND x.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_Ws_MetricSamples_Insert BEFORE INSERT ON MetricSamples
BEGIN
    SELECT RAISE(ABORT, 'The deployment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Deployments x WHERE x.Id = NEW.DeploymentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_MetricRollups_Insert BEFORE INSERT ON MetricRollups
BEGIN
    SELECT RAISE(ABORT, 'The deployment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Deployments x WHERE x.Id = NEW.DeploymentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ThresholdBreaches_Insert BEFORE INSERT ON ThresholdBreaches
BEGIN
    SELECT RAISE(ABORT, 'The deployment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Deployments x WHERE x.Id = NEW.DeploymentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ControlActions_Insert BEFORE INSERT ON DeploymentControlActions
BEGIN
    SELECT RAISE(ABORT, 'The deployment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Deployments x WHERE x.Id = NEW.DeploymentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The breach belongs to another deployment')
     WHERE EXISTS (SELECT 1 FROM ThresholdBreaches x WHERE x.Id = NEW.BreachId AND x.DeploymentId IS NOT NEW.DeploymentId);
END;
CREATE TRIGGER trg_Ws_MetricSamples_Update BEFORE UPDATE OF WorkspaceId ON MetricSamples WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_MetricRollups_Update BEFORE UPDATE OF WorkspaceId ON MetricRollups WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ThresholdBreaches_Update BEFORE UPDATE OF WorkspaceId ON ThresholdBreaches WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_DeploymentControlActions_Update BEFORE UPDATE OF WorkspaceId ON DeploymentControlActions WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ApprovalPolicies_Update BEFORE UPDATE OF WorkspaceId ON ApprovalPolicies WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_PolicyRequirements_Insert BEFORE INSERT ON ApprovalPolicyRequirements
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE NEW.EligibleKind = 'Team'
       AND NOT EXISTS (SELECT 1 FROM Teams x JOIN ApprovalPolicies p ON p.Id = NEW.PolicyId WHERE x.Id = NEW.EligibleValue AND x.WorkspaceId = p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_PolicyRequirements_Update BEFORE UPDATE OF PolicyId, EligibleKind, EligibleValue ON ApprovalPolicyRequirements
BEGIN
    SELECT RAISE(ABORT, 'The team belongs to another workspace')
     WHERE NEW.EligibleKind = 'Team'
       AND NOT EXISTS (SELECT 1 FROM Teams x JOIN ApprovalPolicies p ON p.Id = NEW.PolicyId WHERE x.Id = NEW.EligibleValue AND x.WorkspaceId = p.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Approvals_Insert BEFORE INSERT ON Approvals
BEGIN
    SELECT RAISE(ABORT, 'The train belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The environment belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM Environments x WHERE x.Id = NEW.EnvironmentId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_Approvals_Update BEFORE UPDATE OF WorkspaceId, ReleaseTrainId, EnvironmentId ON Approvals
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'An approval keeps its release and environment')
     WHERE NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.EnvironmentId IS NOT OLD.EnvironmentId;
END;
CREATE TRIGGER trg_Template_ApproverNotAuthor_Insert BEFORE INSERT ON TrainTemplates
WHEN NEW.Status = 'Approved' AND NEW.ApprovedByUserId IS NOT NULL
 AND (NEW.ApprovedByUserId IS NEW.CreatedByUserId OR NEW.ApprovedByUserId IS NEW.LastEditedByUserId)
BEGIN SELECT RAISE(ABORT, 'Separation of duties: the author of a template cannot approve it'); END;
CREATE TRIGGER trg_Template_ApproverNotAuthor_Update BEFORE UPDATE OF Status, ApprovedByUserId ON TrainTemplates
WHEN NEW.Status = 'Approved' AND NEW.ApprovedByUserId IS NOT NULL
 AND (NEW.ApprovedByUserId IS NEW.CreatedByUserId OR NEW.ApprovedByUserId IS NEW.LastEditedByUserId)
BEGIN SELECT RAISE(ABORT, 'Separation of duties: the author of a template cannot approve it'); END;
CREATE TRIGGER trg_Gate_TemplateLocked_Insert BEFORE INSERT ON StageGates
WHEN NEW.TemplateLocked = 1
 AND NOT EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.TemplateId IS NOT NULL)
BEGIN SELECT RAISE(ABORT, 'Only a gate of a release made from a template can come from a template'); END;
CREATE TRIGGER trg_Gate_TemplateLocked_Update BEFORE UPDATE OF GateClass, TemplateLocked ON StageGates
WHEN OLD.TemplateLocked = 1 AND (NEW.GateClass <> 'Compliance' OR NEW.TemplateLocked = 0)
BEGIN SELECT RAISE(ABORT, 'A Compliance gate from the approved template cannot be downgraded or unlocked; request a waiver to skip it'); END;
CREATE TRIGGER trg_Gate_TemplateLocked_Delete BEFORE DELETE ON StageGates
WHEN OLD.TemplateLocked = 1 AND EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = OLD.ReleaseTrainId)
BEGIN SELECT RAISE(ABORT, 'A Compliance gate from the approved template cannot be removed; request a waiver to skip it'); END;
CREATE TRIGGER trg_Ws_WebhookSubscriptions_Update BEFORE UPDATE OF WorkspaceId ON WebhookSubscriptions WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_WebhookDeliveries_Insert BEFORE INSERT ON WebhookDeliveries
BEGIN
    SELECT RAISE(ABORT, 'The subscription belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookSubscriptions x WHERE x.Id = NEW.SubscriptionId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_WebhookDeliveries_Update BEFORE UPDATE OF WorkspaceId, SubscriptionId ON WebhookDeliveries WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.SubscriptionId IS NOT OLD.SubscriptionId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_WebhookDeliveryAttempts_Insert BEFORE INSERT ON WebhookDeliveryAttempts
BEGIN
    SELECT RAISE(ABORT, 'The delivery belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM WebhookDeliveries x WHERE x.Id = NEW.DeliveryId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_WebhookDeliveryAttempts_Update BEFORE UPDATE OF WorkspaceId, DeliveryId ON WebhookDeliveryAttempts WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.DeliveryId IS NOT OLD.DeliveryId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Webhook_FinishedDeliveryIsFinal BEFORE UPDATE OF Status ON WebhookDeliveries
WHEN OLD.Status IN ('Delivered','DeadLetter') AND NEW.Status IS NOT OLD.Status
BEGIN SELECT RAISE(ABORT, 'A finished webhook delivery does not change; replay it to send it again'); END;
CREATE TRIGGER trg_Ws_ChangeRequests_Insert BEFORE INSERT ON ChangeRequests
BEGIN
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The Go/No-Go decision belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GoNoGoDecisions g JOIN ReleaseTrains x ON x.Id = g.ReleaseTrainId WHERE g.Id = NEW.GoNoGoDecisionId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The Go/No-Go decision belongs to another release')
     WHERE NEW.ReleaseTrainId IS NOT NULL AND EXISTS (SELECT 1 FROM GoNoGoDecisions g WHERE g.Id = NEW.GoNoGoDecisionId AND g.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The requester is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The person who created the change is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.CreatedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ChangeRequests_Update BEFORE UPDATE OF WorkspaceId, ReleaseTrainId, GoNoGoDecisionId, RequestedByUserId, CreatedByUserId ON ChangeRequests
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains x WHERE x.Id = NEW.ReleaseTrainId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The Go/No-Go decision belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GoNoGoDecisions g JOIN ReleaseTrains x ON x.Id = g.ReleaseTrainId WHERE g.Id = NEW.GoNoGoDecisionId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The Go/No-Go decision belongs to another release')
     WHERE NEW.ReleaseTrainId IS NOT NULL AND EXISTS (SELECT 1 FROM GoNoGoDecisions g WHERE g.Id = NEW.GoNoGoDecisionId AND g.ReleaseTrainId IS NOT NEW.ReleaseTrainId);
    SELECT RAISE(ABORT, 'The requester is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The person who created the change is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.CreatedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CabMeetings_Insert BEFORE INSERT ON CabMeetings
BEGIN
    SELECT RAISE(ABORT, 'The chair is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.ChairUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CabMeetings_Update BEFORE UPDATE OF WorkspaceId, ChairUserId ON CabMeetings
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The chair is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.ChairUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CabAgendaItems_Insert BEFORE INSERT ON CabAgendaItems
BEGIN
    SELECT RAISE(ABORT, 'The change belongs to another workspace than the meeting')
     WHERE EXISTS (SELECT 1 FROM CabMeetings m JOIN ChangeRequests c ON c.Id = NEW.ChangeRequestId WHERE m.Id = NEW.MeetingId AND c.WorkspaceId IS NOT m.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CabAgendaItems_Update BEFORE UPDATE OF MeetingId, ChangeRequestId ON CabAgendaItems
BEGIN
    SELECT RAISE(ABORT, 'An agenda item keeps its meeting and its change')
     WHERE NEW.MeetingId IS NOT OLD.MeetingId OR NEW.ChangeRequestId IS NOT OLD.ChangeRequestId;
END;
CREATE TRIGGER trg_Ws_CabAttendees_Insert BEFORE INSERT ON CabAttendees
BEGIN
    SELECT RAISE(ABORT, 'The attendee is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM CabMeetings m JOIN WorkspaceMembers wm ON wm.WorkspaceId = m.WorkspaceId WHERE m.Id = NEW.MeetingId AND wm.UserId = NEW.UserId);
END;
CREATE TRIGGER trg_Ws_CabAttendees_Update BEFORE UPDATE OF MeetingId, UserId ON CabAttendees
BEGIN
    SELECT RAISE(ABORT, 'An attendee row keeps its meeting and its person')
     WHERE NEW.MeetingId IS NOT OLD.MeetingId OR NEW.UserId IS NOT OLD.UserId;
END;
CREATE TRIGGER trg_Ws_CabDecisions_Insert BEFORE INSERT ON CabDecisions
BEGIN
    SELECT RAISE(ABORT, 'The meeting belongs to another workspace than the change')
     WHERE EXISTS (SELECT 1 FROM CabMeetings m JOIN ChangeRequests c ON c.Id = NEW.ChangeRequestId WHERE m.Id = NEW.MeetingId AND m.WorkspaceId IS NOT c.WorkspaceId);
    SELECT RAISE(ABORT, 'The decider is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM ChangeRequests c JOIN WorkspaceMembers wm ON wm.WorkspaceId = c.WorkspaceId WHERE c.Id = NEW.ChangeRequestId AND wm.UserId = NEW.DecidedByUserId);
END;
CREATE TRIGGER trg_CabDecision_NoUpdate BEFORE UPDATE ON CabDecisions BEGIN SELECT RAISE(ABORT, 'CAB decisions are immutable'); END;
CREATE TRIGGER trg_CabDecision_NoDelete BEFORE DELETE ON CabDecisions BEGIN SELECT RAISE(ABORT, 'CAB decisions are immutable'); END;
CREATE TRIGGER trg_Change_NoDelete BEFORE DELETE ON ChangeRequests BEGIN SELECT RAISE(ABORT, 'A change request is kept for the record; cancel it instead'); END;
CREATE TRIGGER trg_CabMeeting_Transition BEFORE UPDATE OF Status ON CabMeetings
WHEN NEW.Status IS NOT OLD.Status
 AND NOT ((OLD.Status = 'Planned' AND NEW.Status IN ('InProgress','Cancelled')) OR (OLD.Status = 'InProgress' AND NEW.Status IN ('Completed','Cancelled')))
BEGIN SELECT RAISE(ABORT, 'Illegal CAB meeting status move'); END;
CREATE TRIGGER trg_Change_Transition BEFORE UPDATE OF Status ON ChangeRequests
WHEN NEW.Status IS NOT OLD.Status
 AND NOT ((OLD.Status = 'Draft' AND NEW.Status IN ('Submitted','Cancelled'))
       OR (OLD.Status = 'Submitted' AND NEW.Status IN ('Approved','Rejected','Cancelled','Implemented'))
       OR (OLD.Status = 'Approved' AND NEW.Status IN ('Implemented','Cancelled'))
       OR (OLD.Status = 'Implemented' AND NEW.Status = 'Closed'))
BEGIN SELECT RAISE(ABORT, 'Illegal change request status move'); END;
CREATE TRIGGER trg_Change_OnlyEmergencyBeforeApproval BEFORE UPDATE OF Status ON ChangeRequests
WHEN OLD.Status = 'Submitted' AND NEW.Status = 'Implemented' AND NEW.ChangeType <> 'Emergency'
BEGIN SELECT RAISE(ABORT, 'Only an Emergency change can be implemented before it is approved'); END;
CREATE TRIGGER trg_Change_DecisionOnRecord BEFORE UPDATE OF Status ON ChangeRequests
WHEN NEW.Status IN ('Approved','Rejected') AND OLD.Status = 'Submitted'
 AND NOT EXISTS (SELECT 1 FROM CabDecisions d WHERE d.ChangeRequestId = NEW.Id AND d.Retroactive = 0 AND d.Decision = NEW.Status AND d.DecidedByUserId IS NEW.DecidedByUserId)
BEGIN SELECT RAISE(ABORT, 'A change is approved or rejected by a recorded CAB decision'); END;
CREATE TRIGGER trg_Change_EmergencyNeedsReview BEFORE UPDATE OF Status ON ChangeRequests
WHEN NEW.Status = 'Closed' AND OLD.Status IS NOT NEW.Status AND NEW.ChangeType = 'Emergency'
 AND NOT EXISTS (SELECT 1 FROM CabDecisions d WHERE d.ChangeRequestId = NEW.Id AND d.Decision IN ('Approved','Rejected') AND d.DecidedByUserId IS NOT NEW.RequestedByUserId)
BEGIN SELECT RAISE(ABORT, 'Separation of duties: an Emergency change needs a review by a second person before it can be closed'); END;
CREATE TRIGGER trg_Change_ChairNotSoleApprover BEFORE UPDATE OF Status ON ChangeRequests
WHEN NEW.Status = 'Approved' AND OLD.Status IS NOT NEW.Status
 AND EXISTS (SELECT 1 FROM CabDecisions d JOIN CabMeetings m ON (m.Id = d.MeetingId OR EXISTS (SELECT 1 FROM CabAgendaItems a WHERE a.MeetingId = m.Id AND a.ChangeRequestId = NEW.Id))
              WHERE d.ChangeRequestId = NEW.Id AND d.Decision = 'Approved' AND d.Retroactive = 0 AND m.ChairUserId = d.DecidedByUserId
                AND (d.DecidedByUserId IS NEW.CreatedByUserId OR d.DecidedByUserId IS NEW.RequestedByUserId))
 AND NOT EXISTS (SELECT 1 FROM CabDecisions d2 WHERE d2.ChangeRequestId = NEW.Id AND d2.Decision = 'Approved' AND d2.Retroactive = 0
                  AND d2.DecidedByUserId IS NOT NEW.CreatedByUserId AND d2.DecidedByUserId IS NOT NEW.RequestedByUserId)
BEGIN SELECT RAISE(ABORT, 'Separation of duties: the CAB chair cannot be the only approver of a change they raised; a second approver is needed'); END;
CREATE TRIGGER trg_Change_Separation BEFORE UPDATE OF Status, DecidedByUserId, LastChangedByUserId ON ChangeRequests
WHEN NEW.Status IN ('Approved','Rejected') AND OLD.Status IS NOT NEW.Status
 AND (NEW.DecidedByUserId IS NEW.RequestedByUserId OR NEW.LastChangedByUserId IS NEW.RequestedByUserId)
BEGIN SELECT RAISE(ABORT, 'Separation of duties: you cannot approve or reject a change you requested'); END;
CREATE TRIGGER trg_CabDecision_ChangeState BEFORE INSERT ON CabDecisions
BEGIN
    SELECT RAISE(ABORT, 'A decision is recorded while the change is waiting for the CAB (Submitted)')
     WHERE NEW.Retroactive = 0 AND NOT EXISTS (SELECT 1 FROM ChangeRequests c WHERE c.Id = NEW.ChangeRequestId AND c.Status = 'Submitted');
    SELECT RAISE(ABORT, 'A retroactive review is only for an Emergency change that has been implemented')
     WHERE NEW.Retroactive = 1 AND NOT EXISTS (SELECT 1 FROM ChangeRequests c WHERE c.Id = NEW.ChangeRequestId AND c.ChangeType = 'Emergency' AND c.Status = 'Implemented');
END;
CREATE TRIGGER trg_CabDecision_Separation BEFORE INSERT ON CabDecisions
WHEN NEW.Decision IN ('Approved','Rejected')
BEGIN
    SELECT RAISE(ABORT, 'Separation of duties: you cannot approve or reject a change you requested')
     WHERE EXISTS (SELECT 1 FROM ChangeRequests c WHERE c.Id = NEW.ChangeRequestId AND c.RequestedByUserId IS NEW.DecidedByUserId);
END;
CREATE TRIGGER trg_Ws_AiActions_Insert BEFORE INSERT ON AiActions
BEGIN
    SELECT RAISE(ABORT, 'The person who asked is not a member of this workspace')
     WHERE NEW.RequestedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The person who decided is not a member of this workspace')
     WHERE NEW.DecidedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.DecidedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_AiActions_Update BEFORE UPDATE OF WorkspaceId, RequestedByUserId, DecidedByUserId ON AiActions
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The person who asked is not a member of this workspace')
     WHERE NEW.RequestedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The person who decided is not a member of this workspace')
     WHERE NEW.DecidedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.DecidedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_AiAction_RecordIsImmutable BEFORE UPDATE ON AiActions
WHEN NEW.Feature IS NOT OLD.Feature OR NEW.Provider IS NOT OLD.Provider OR NEW.Model IS NOT OLD.Model OR NEW.ServedModel IS NOT OLD.ServedModel
  OR NEW.PromptTemplateVersion IS NOT OLD.PromptTemplateVersion OR NEW.PromptHash IS NOT OLD.PromptHash OR NEW.InputRefsJson IS NOT OLD.InputRefsJson OR NEW.InputHash IS NOT OLD.InputHash
  OR NEW.Outcome IS NOT OLD.Outcome OR NEW.Detail IS NOT OLD.Detail OR NEW.OutputText IS NOT OLD.OutputText OR NEW.OutputHash IS NOT OLD.OutputHash
  OR NEW.InputTokens IS NOT OLD.InputTokens OR NEW.OutputTokens IS NOT OLD.OutputTokens OR NEW.CacheReadTokens IS NOT OLD.CacheReadTokens OR NEW.CacheWriteTokens IS NOT OLD.CacheWriteTokens
  OR NEW.Attempts IS NOT OLD.Attempts OR NEW.Redactions IS NOT OLD.Redactions OR NEW.Batch IS NOT OLD.Batch OR NEW.SubjectType IS NOT OLD.SubjectType OR NEW.SubjectId IS NOT OLD.SubjectId
  OR NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.RequestedByUserId IS NOT OLD.RequestedByUserId OR NEW.RequestedAt IS NOT OLD.RequestedAt
BEGIN SELECT RAISE(ABORT, 'An AI action record does not change; only the human decision is added'); END;
CREATE TRIGGER trg_AiAction_NoDelete BEFORE DELETE ON AiActions
BEGIN SELECT RAISE(ABORT, 'AI actions are kept for the record'); END;
CREATE TRIGGER trg_AiAction_DecisionIsFinal BEFORE UPDATE ON AiActions
WHEN OLD.Decision <> 'Pending'
BEGIN SELECT RAISE(ABORT, 'The human decision on an AI action is final'); END;
CREATE TRIGGER trg_Ws_AiAllowancePeriods_Update BEFORE UPDATE OF WorkspaceId ON AiAllowancePeriods
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
END;
CREATE TRIGGER trg_AiPeriod_RecordIsFixed BEFORE UPDATE ON AiAllowancePeriods
WHEN NEW.PeriodStart IS NOT OLD.PeriodStart OR NEW.PeriodEnd IS NOT OLD.PeriodEnd OR NEW.IncludedMicroUsd IS NOT OLD.IncludedMicroUsd
  OR NEW.SoftCapPercent IS NOT OLD.SoftCapPercent OR NEW.ChatSharePercent IS NOT OLD.ChatSharePercent OR NEW.OpenedAt IS NOT OLD.OpenedAt
BEGIN SELECT RAISE(ABORT, 'The allowance of an AI period is fixed when the period opens; credit packs are what add to it'); END;
CREATE TRIGGER trg_AiPeriod_UsageNeverFalls BEFORE UPDATE ON AiAllowancePeriods
WHEN NEW.UsedMicroUsd < OLD.UsedMicroUsd OR NEW.ChatUsedMicroUsd < OLD.ChatUsedMicroUsd OR NEW.PackMicroUsd < OLD.PackMicroUsd
BEGIN SELECT RAISE(ABORT, 'AI usage and credit packs never go down; the ledger is the record'); END;
CREATE TRIGGER trg_AiPeriod_ReservationWithinAllowance BEFORE UPDATE ON AiAllowancePeriods
WHEN NEW.ReservedMicroUsd > OLD.ReservedMicroUsd AND NEW.UsedMicroUsd + NEW.ReservedMicroUsd > NEW.IncludedMicroUsd + NEW.PackMicroUsd
BEGIN SELECT RAISE(ABORT, 'The AI allowance for this period is used up'); END;
CREATE TRIGGER trg_AiPeriod_ChatCappedFirst BEFORE UPDATE ON AiAllowancePeriods
WHEN NEW.ChatReservedMicroUsd > OLD.ChatReservedMicroUsd
 AND (NEW.ChatUsedMicroUsd + NEW.ChatReservedMicroUsd > (NEW.IncludedMicroUsd + NEW.PackMicroUsd) * NEW.ChatSharePercent / 100
   OR NEW.UsedMicroUsd + NEW.ReservedMicroUsd > (NEW.IncludedMicroUsd + NEW.PackMicroUsd) * NEW.SoftCapPercent / 100)
BEGIN SELECT RAISE(ABORT, 'Chat is capped first: its share of the AI allowance or the soft cap is reached'); END;
CREATE TRIGGER trg_AiPeriod_NoDelete BEFORE DELETE ON AiAllowancePeriods
BEGIN SELECT RAISE(ABORT, 'AI allowance periods are kept for the record'); END;
CREATE TRIGGER trg_Ws_AiUsageLedger_Insert BEFORE INSERT ON AiUsageLedger
BEGIN
    SELECT RAISE(ABORT, 'The person who asked is not a member of this workspace')
     WHERE NEW.RequestedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The allowance period belongs to another workspace')
     WHERE NOT EXISTS (SELECT 1 FROM AiAllowancePeriods p WHERE p.Id = NEW.PeriodId AND p.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The AI action belongs to another workspace')
     WHERE NEW.AiActionId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AiActions a WHERE a.Id = NEW.AiActionId AND a.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_AiUsageLedger_Update BEFORE UPDATE OF WorkspaceId, PeriodId, RequestedByUserId, AiActionId ON AiUsageLedger
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
    SELECT RAISE(ABORT, 'The person who asked is not a member of this workspace')
     WHERE NEW.RequestedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.RequestedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The allowance period belongs to another workspace')
     WHERE NOT EXISTS (SELECT 1 FROM AiAllowancePeriods p WHERE p.Id = NEW.PeriodId AND p.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The AI action belongs to another workspace')
     WHERE NEW.AiActionId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM AiActions a WHERE a.Id = NEW.AiActionId AND a.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_AiLedger_RecordIsFixed BEFORE UPDATE ON AiUsageLedger
WHEN NEW.PeriodId IS NOT OLD.PeriodId OR NEW.Feature IS NOT OLD.Feature OR NEW.Class IS NOT OLD.Class OR NEW.Model IS NOT OLD.Model OR NEW.Batch IS NOT OLD.Batch
  OR NEW.RequestedByUserId IS NOT OLD.RequestedByUserId OR NEW.ReservedMicroUsd IS NOT OLD.ReservedMicroUsd OR NEW.ReservedAt IS NOT OLD.ReservedAt
BEGIN SELECT RAISE(ABORT, 'An AI usage entry does not change once written; only its settlement is added'); END;
CREATE TRIGGER trg_AiLedger_NoDelete BEFORE DELETE ON AiUsageLedger
BEGIN SELECT RAISE(ABORT, 'AI usage entries are kept for the record'); END;
CREATE TRIGGER trg_AiLedger_SettledIsFinal BEFORE UPDATE ON AiUsageLedger
WHEN OLD.State <> 'Reserved'
BEGIN SELECT RAISE(ABORT, 'A settled AI usage entry is final'); END;
CREATE TRIGGER trg_Ws_AiCreditPacks_Insert BEFORE INSERT ON AiCreditPacks
BEGIN
    SELECT RAISE(ABORT, 'The person who granted the pack is not a member of this workspace')
     WHERE NEW.GrantedByUserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.GrantedByUserId AND m.WorkspaceId = NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The allowance period belongs to another workspace')
     WHERE NOT EXISTS (SELECT 1 FROM AiAllowancePeriods p WHERE p.Id = NEW.PeriodId AND p.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_AiCreditPacks_Update BEFORE UPDATE OF WorkspaceId ON AiCreditPacks
BEGIN
    SELECT RAISE(ABORT, 'A row cannot move to another workspace') WHERE NEW.WorkspaceId IS NOT OLD.WorkspaceId;
END;
CREATE TRIGGER trg_AiPack_Immutable BEFORE UPDATE ON AiCreditPacks
BEGIN SELECT RAISE(ABORT, 'A credit pack never changes once granted'); END;
CREATE TRIGGER trg_AiPack_NoDelete BEFORE DELETE ON AiCreditPacks
BEGIN SELECT RAISE(ABORT, 'Credit packs are kept for the record'); END;
CREATE TRIGGER trg_Ws_EmailOutbox_Insert BEFORE INSERT ON EmailOutbox
BEGIN
    SELECT RAISE(ABORT, 'The recipient is not a member of this workspace')
     WHERE NEW.UserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.UserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_EmailOutbox_Update BEFORE UPDATE OF WorkspaceId, UserId ON EmailOutbox WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.UserId IS NOT OLD.UserId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_EmailSuppressions_Update BEFORE UPDATE OF WorkspaceId ON EmailSuppressions WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_NotificationPreferences_Insert BEFORE INSERT ON NotificationPreferences
BEGIN
    SELECT RAISE(ABORT, 'The person is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.UserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_NotificationPreferences_Update BEFORE UPDATE OF WorkspaceId, UserId ON NotificationPreferences WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.UserId IS NOT OLD.UserId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Email_MessageIsImmutable BEFORE UPDATE ON EmailOutbox
WHEN NEW.ToAddress IS NOT OLD.ToAddress OR NEW.Category IS NOT OLD.Category OR NEW.Subject IS NOT OLD.Subject OR NEW.BodyText IS NOT OLD.BodyText OR NEW.BodyHtml IS NOT OLD.BodyHtml
  OR NEW.EntityType IS NOT OLD.EntityType OR NEW.EntityId IS NOT OLD.EntityId OR NEW.DedupKey IS NOT OLD.DedupKey OR NEW.CreatedAt IS NOT OLD.CreatedAt
BEGIN SELECT RAISE(ABORT, 'A queued email does not change; only its delivery state does'); END;
CREATE TRIGGER trg_Email_FinishedIsFinal BEFORE UPDATE OF Status ON EmailOutbox
WHEN NEW.Status IS NOT OLD.Status AND (OLD.Status IN ('Bounced','DeadLetter','Suppressed') OR (OLD.Status = 'Sent' AND NEW.Status <> 'Bounced'))
BEGIN SELECT RAISE(ABORT, 'A finished email does not change state again'); END;
CREATE TRIGGER trg_Ws_CabMeetingSeries_Insert BEFORE INSERT ON CabMeetingSeries
BEGIN
    SELECT RAISE(ABORT, 'The chair is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.ChairUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_CabMeetingSeries_Update BEFORE UPDATE OF WorkspaceId ON CabMeetingSeries WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_CabMeetings_Series BEFORE INSERT ON CabMeetings WHEN NEW.SeriesId IS NOT NULL
BEGIN
    SELECT RAISE(ABORT, 'The series belongs to another workspace than the meeting')
     WHERE NOT EXISTS (SELECT 1 FROM CabMeetingSeries s WHERE s.Id = NEW.SeriesId AND s.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_CabMeetings_SeriesFixed BEFORE UPDATE OF SeriesId, SeriesIndex ON CabMeetings WHEN NEW.SeriesId IS NOT OLD.SeriesId OR NEW.SeriesIndex IS NOT OLD.SeriesIndex
BEGIN SELECT RAISE(ABORT, 'A meeting keeps its place in its series'); END;
CREATE TRIGGER trg_CabAttendee_ResponseStamp BEFORE UPDATE OF Response ON CabAttendees WHEN NEW.Response <> 'NoResponse' AND NEW.RespondedAt IS NULL
BEGIN SELECT RAISE(ABORT, 'A response carries the time it was given'); END;
CREATE TRIGGER trg_CabAttendee_ResponseOpen BEFORE UPDATE OF Response ON CabAttendees WHEN NEW.Response IS NOT OLD.Response
BEGIN
    SELECT RAISE(ABORT, 'A meeting that is over takes no more responses')
     WHERE EXISTS (SELECT 1 FROM CabMeetings m WHERE m.Id = NEW.MeetingId AND m.Status IN ('Completed','Cancelled'));
END;
CREATE TRIGGER trg_Ws_InboundWebhookEndpoints_Update BEFORE UPDATE OF WorkspaceId ON InboundWebhookEndpoints WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_InboundWebhookDeliveries_Insert BEFORE INSERT ON InboundWebhookDeliveries
BEGIN
    SELECT RAISE(ABORT, 'The endpoint belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM InboundWebhookEndpoints x WHERE x.Id = NEW.EndpointId AND x.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_InboundWebhookDeliveries_Update BEFORE UPDATE OF WorkspaceId, EndpointId ON InboundWebhookDeliveries WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.EndpointId IS NOT OLD.EndpointId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Inbound_EventIdentityIsFixed BEFORE UPDATE OF SenderDeliveryId, EventType, BodySha256, ReceivedAt ON InboundWebhookDeliveries
WHEN NEW.SenderDeliveryId IS NOT OLD.SenderDeliveryId OR NEW.EventType IS NOT OLD.EventType OR NEW.BodySha256 IS NOT OLD.BodySha256 OR NEW.ReceivedAt IS NOT OLD.ReceivedAt
BEGIN SELECT RAISE(ABORT, 'A received webhook event does not change; replay it to process it again'); END;
CREATE TRIGGER trg_Inbound_FinishedDeliveryIsFinal BEFORE UPDATE OF Status ON InboundWebhookDeliveries
WHEN OLD.Status IN ('Processed','Ignored') AND NEW.Status IS NOT OLD.Status
BEGIN SELECT RAISE(ABORT, 'A processed webhook delivery does not change state again'); END;
CREATE TRIGGER trg_Ws_JiraWritebackSettings_Update BEFORE UPDATE OF WorkspaceId ON JiraWritebackSettings WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_JiraWritebacks_Insert BEFORE INSERT ON JiraWritebacks
BEGIN
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_JiraWritebacks_Update BEFORE UPDATE OF WorkspaceId ON JiraWritebacks WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Jira_WritebackIdentityIsFixed BEFORE UPDATE OF ReleaseTrainId, IssueKey, Kind ON JiraWritebacks
WHEN NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.IssueKey IS NOT OLD.IssueKey OR NEW.Kind IS NOT OLD.Kind
BEGIN SELECT RAISE(ABORT, 'A write-back keeps its release, its issue and its kind'); END;
CREATE TRIGGER trg_Jira_WritebackStartsPending BEFORE INSERT ON JiraWritebacks WHEN NEW.ApprovedByUserId IS NULL AND NEW.Status <> 'Pending'
BEGIN
    SELECT RAISE(ABORT, 'This workspace requires a person to approve each Jira write-back')
     WHERE EXISTS (SELECT 1 FROM JiraWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.RequireApproval = 1);
END;
CREATE TRIGGER trg_Jira_WritebackNeedsApprover BEFORE UPDATE OF Status ON JiraWritebacks WHEN NEW.Status IN ('Approved','Applied') AND NEW.ApprovedByUserId IS NULL
BEGIN
    SELECT RAISE(ABORT, 'This workspace requires a person to approve each Jira write-back')
     WHERE EXISTS (SELECT 1 FROM JiraWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.RequireApproval = 1);
END;
CREATE TRIGGER trg_Jira_WritebackAppliedNeedsApproved BEFORE UPDATE OF Status ON JiraWritebacks WHEN NEW.Status = 'Applied' AND OLD.Status <> 'Approved'
BEGIN SELECT RAISE(ABORT, 'A Jira write-back is applied only after it was approved'); END;
CREATE TRIGGER trg_Jira_WritebackSwitchedOn BEFORE UPDATE OF Status ON JiraWritebacks WHEN NEW.Status = 'Applied'
BEGIN
    SELECT RAISE(ABORT, 'Jira write-back is switched off for this workspace, so nothing is written')
     WHERE NOT EXISTS (SELECT 1 FROM JiraWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.WriteEnabled = 1);
END;
CREATE TRIGGER trg_Ws_ExecDigestSettings_Update BEFORE UPDATE OF WorkspaceId ON ExecDigestSettings WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ExecDigestRecipients_Insert BEFORE INSERT ON ExecDigestRecipients
BEGIN
    SELECT RAISE(ABORT, 'The recipient is not a member of this workspace')
     WHERE NEW.UserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.UserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ExecDigestRecipients_Update BEFORE UPDATE OF WorkspaceId ON ExecDigestRecipients WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ExecDigestSends_Update BEFORE UPDATE OF WorkspaceId ON ExecDigestSends WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_ExecDigest_SenderIsMember_Insert BEFORE INSERT ON ExecDigestSettings
BEGIN
    SELECT RAISE(ABORT, 'The sender is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.SenderUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ExecDigest_SenderIsMember_Update BEFORE UPDATE OF SenderUserId ON ExecDigestSettings
BEGIN
    SELECT RAISE(ABORT, 'The sender is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.SenderUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ExecDigest_NeedsRecipient_Insert BEFORE INSERT ON ExecDigestSettings WHEN NEW.Enabled = 1
BEGIN
    SELECT RAISE(ABORT, 'The executive digest needs at least one recipient before it is switched on')
     WHERE NOT EXISTS (SELECT 1 FROM ExecDigestRecipients r WHERE r.WorkspaceId = NEW.WorkspaceId AND r.UnsubscribedAt IS NULL);
END;
CREATE TRIGGER trg_ExecDigest_NeedsRecipient_Update BEFORE UPDATE OF Enabled ON ExecDigestSettings WHEN NEW.Enabled = 1 AND OLD.Enabled = 0
BEGIN
    SELECT RAISE(ABORT, 'The executive digest needs at least one recipient before it is switched on')
     WHERE NOT EXISTS (SELECT 1 FROM ExecDigestRecipients r WHERE r.WorkspaceId = NEW.WorkspaceId AND r.UnsubscribedAt IS NULL);
END;
CREATE TRIGGER trg_ExecDigest_RecipientIdentityIsFixed BEFORE UPDATE OF UserId, Address ON ExecDigestRecipients WHEN NEW.UserId IS NOT OLD.UserId OR NEW.Address IS NOT OLD.Address
BEGIN SELECT RAISE(ABORT, 'A recipient keeps their person or address; remove them and add the new one'); END;
CREATE TRIGGER trg_ExecDigest_SendIdentityIsFixed BEFORE UPDATE OF PeriodKey, Kind, Scope, SenderUserId ON ExecDigestSends
WHEN NEW.PeriodKey IS NOT OLD.PeriodKey OR NEW.Kind IS NOT OLD.Kind OR NEW.Scope IS NOT OLD.Scope OR NEW.SenderUserId IS NOT OLD.SenderUserId
BEGIN SELECT RAISE(ABORT, 'A digest send keeps its period, its kind, its scope and its sender'); END;
CREATE TRIGGER trg_ExecDigest_CopyIsFixed BEFORE UPDATE ON ExecDigestSends
WHEN OLD.BodyHash IS NOT NULL AND (NEW.BodyHash IS NOT OLD.BodyHash OR NEW.BodyText IS NOT OLD.BodyText OR NEW.BodyHtml IS NOT OLD.BodyHtml OR NEW.Subject IS NOT OLD.Subject OR NEW.ScopeWorkspaceIds IS NOT OLD.ScopeWorkspaceIds OR NEW.SnapshotJson IS NOT OLD.SnapshotJson)
BEGIN SELECT RAISE(ABORT, 'The stored copy of a digest does not change'); END;
CREATE TRIGGER trg_ExecDigest_FinishedIsFinal BEFORE UPDATE OF Status ON ExecDigestSends WHEN NEW.Status IS NOT OLD.Status AND OLD.Status IN ('Queued','NoData','Failed')
BEGIN SELECT RAISE(ABORT, 'A finished digest send does not change state again'); END;
CREATE TRIGGER trg_Ws_MilestoneDependencies_Insert BEFORE INSERT ON MilestoneDependencies
BEGIN
    SELECT RAISE(ABORT, 'A milestone cannot depend on a milestone of another workspace')
     WHERE EXISTS (SELECT 1 FROM TrainMilestones a JOIN ReleaseTrains ta ON ta.Id = a.ReleaseTrainId, TrainMilestones b JOIN ReleaseTrains tb ON tb.Id = b.ReleaseTrainId
                    WHERE a.Id = NEW.MilestoneId AND b.Id = NEW.DependsOnMilestoneId AND ta.WorkspaceId IS NOT tb.WorkspaceId);
END;
CREATE TRIGGER trg_MilestoneDep_NoCycle BEFORE INSERT ON MilestoneDependencies
BEGIN
    SELECT RAISE(ABORT, 'A milestone cannot depend on itself, directly or through other milestones')
     WHERE EXISTS (WITH RECURSIVE up(id) AS (SELECT NEW.DependsOnMilestoneId UNION SELECT d.DependsOnMilestoneId FROM MilestoneDependencies d JOIN up ON d.MilestoneId = up.id)
                   SELECT 1 FROM up WHERE id = NEW.MilestoneId);
END;
CREATE TRIGGER trg_MilestoneDep_IdentityIsFixed BEFORE UPDATE ON MilestoneDependencies
WHEN NEW.MilestoneId IS NOT OLD.MilestoneId OR NEW.DependsOnMilestoneId IS NOT OLD.DependsOnMilestoneId
BEGIN SELECT RAISE(ABORT, 'A dependency keeps its two milestones; remove it and add another'); END;
CREATE TRIGGER trg_Ws_ScheduledReports_Update BEFORE UPDATE OF WorkspaceId ON ScheduledReports WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ScheduledReportRecipients_Insert BEFORE INSERT ON ScheduledReportRecipients
BEGIN
    SELECT RAISE(ABORT, 'The recipient is not a member of this workspace')
     WHERE NEW.UserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.UserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ScheduledReportRecipients_Update BEFORE UPDATE OF WorkspaceId ON ScheduledReportRecipients WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ScheduledReportSends_Update BEFORE UPDATE OF WorkspaceId ON ScheduledReportSends WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_ScheduledReport_OwnerIsMember_Insert BEFORE INSERT ON ScheduledReports
BEGIN
    SELECT RAISE(ABORT, 'The owner of a scheduled report is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ScheduledReport_OwnerIsMember_Update BEFORE UPDATE OF OwnerUserId ON ScheduledReports
BEGIN
    SELECT RAISE(ABORT, 'The owner of a scheduled report is not a member of this workspace')
     WHERE NOT EXISTS (SELECT 1 FROM WorkspaceMembers m WHERE m.UserId = NEW.OwnerUserId AND m.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ScheduledReport_RecipientSameWorkspace BEFORE INSERT ON ScheduledReportRecipients
BEGIN
    SELECT RAISE(ABORT, 'A recipient belongs to a schedule of the same workspace')
     WHERE NOT EXISTS (SELECT 1 FROM ScheduledReports s WHERE s.Id = NEW.ScheduleId AND s.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ScheduledReport_SendSameWorkspace BEFORE INSERT ON ScheduledReportSends
BEGIN
    SELECT RAISE(ABORT, 'A send belongs to a schedule of the same workspace')
     WHERE NOT EXISTS (SELECT 1 FROM ScheduledReports s WHERE s.Id = NEW.ScheduleId AND s.WorkspaceId = NEW.WorkspaceId);
END;
CREATE TRIGGER trg_ScheduledReport_NeedsRecipient_Insert BEFORE INSERT ON ScheduledReports WHEN NEW.Status = 'Active'
BEGIN SELECT RAISE(ABORT, 'A scheduled report needs at least one recipient before it is switched on'); END;
CREATE TRIGGER trg_ScheduledReport_NeedsRecipient_Update BEFORE UPDATE OF Status ON ScheduledReports WHEN NEW.Status = 'Active' AND OLD.Status <> 'Active'
BEGIN
    SELECT RAISE(ABORT, 'A scheduled report needs at least one recipient before it is switched on')
     WHERE NOT EXISTS (SELECT 1 FROM ScheduledReportRecipients r WHERE r.ScheduleId = NEW.Id AND r.UnsubscribedAt IS NULL);
END;
CREATE TRIGGER trg_ScheduledReport_KeepsLastRecipient BEFORE DELETE ON ScheduledReportRecipients WHEN OLD.UnsubscribedAt IS NULL
BEGIN
    SELECT RAISE(ABORT, 'The last recipient of a schedule that is on is not removed; pause the schedule first')
     WHERE EXISTS (SELECT 1 FROM ScheduledReports s WHERE s.Id = OLD.ScheduleId AND s.Status = 'Active')
       AND NOT EXISTS (SELECT 1 FROM ScheduledReportRecipients r WHERE r.ScheduleId = OLD.ScheduleId AND r.Id <> OLD.Id AND r.UnsubscribedAt IS NULL);
END;
CREATE TRIGGER trg_ScheduledReport_RecipientIdentityIsFixed BEFORE UPDATE OF ScheduleId, UserId, Address ON ScheduledReportRecipients WHEN NEW.ScheduleId IS NOT OLD.ScheduleId OR NEW.UserId IS NOT OLD.UserId OR NEW.Address IS NOT OLD.Address
BEGIN SELECT RAISE(ABORT, 'A recipient keeps their schedule, person or address; remove them and add the new one'); END;
CREATE TRIGGER trg_ScheduledReport_ReportIsFixed BEFORE UPDATE OF ReportKey ON ScheduledReports WHEN NEW.ReportKey IS NOT OLD.ReportKey
BEGIN SELECT RAISE(ABORT, 'A schedule keeps its report; make a new schedule for another report'); END;
CREATE TRIGGER trg_ScheduledReport_SendIdentityIsFixed BEFORE UPDATE OF ScheduleId, PeriodKey, Kind, ReportKey, Format, OwnerUserId, FiltersJson ON ScheduledReportSends
WHEN NEW.ScheduleId IS NOT OLD.ScheduleId OR NEW.PeriodKey IS NOT OLD.PeriodKey OR NEW.Kind IS NOT OLD.Kind OR NEW.ReportKey IS NOT OLD.ReportKey OR NEW.Format IS NOT OLD.Format OR NEW.OwnerUserId IS NOT OLD.OwnerUserId OR NEW.FiltersJson IS NOT OLD.FiltersJson
BEGIN SELECT RAISE(ABORT, 'A send keeps its schedule, its period, its kind, its report and its owner'); END;
CREATE TRIGGER trg_ScheduledReport_CopyIsFixed BEFORE UPDATE ON ScheduledReportSends
WHEN OLD.BodyHash IS NOT NULL AND (NEW.BodyHash IS NOT OLD.BodyHash OR NEW.BodyText IS NOT OLD.BodyText OR NEW.BodyHtml IS NOT OLD.BodyHtml OR NEW.Subject IS NOT OLD.Subject OR NEW.RowCount IS NOT OLD.RowCount
  OR NEW.AttachmentName IS NOT OLD.AttachmentName OR NEW.AttachmentType IS NOT OLD.AttachmentType OR NEW.AttachmentBase64 IS NOT OLD.AttachmentBase64 OR NEW.AttachmentSha256 IS NOT OLD.AttachmentSha256 OR NEW.AttachmentSize IS NOT OLD.AttachmentSize)
BEGIN SELECT RAISE(ABORT, 'The stored copy of a scheduled report does not change'); END;
CREATE TRIGGER trg_ScheduledReport_CompletedIsFinal BEFORE UPDATE OF Status ON ScheduledReports WHEN NEW.Status IS NOT OLD.Status AND OLD.Status = 'Completed'
BEGIN SELECT RAISE(ABORT, 'A completed schedule does not change state again'); END;
CREATE TRIGGER trg_ScheduledReport_FinishedIsFinal BEFORE UPDATE OF Status ON ScheduledReportSends WHEN NEW.Status IS NOT OLD.Status AND OLD.Status IN ('Queued','NoData','Failed')
BEGIN SELECT RAISE(ABORT, 'A finished scheduled report send does not change state again'); END;
CREATE TRIGGER trg_Ws_ServiceNowWritebackSettings_Update BEFORE UPDATE OF WorkspaceId ON ServiceNowWritebackSettings WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ServiceNowChanges_Insert BEFORE INSERT ON ServiceNowChanges
BEGIN
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ServiceNowChanges_Update BEFORE UPDATE OF WorkspaceId ON ServiceNowChanges WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_ServiceNowCabObservations_Insert BEFORE INSERT ON ServiceNowCabObservations
BEGIN
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_ServiceNowCabObservations_Update BEFORE UPDATE OF WorkspaceId ON ServiceNowCabObservations WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_SN_ChangeIdentityIsFixed BEFORE UPDATE OF ReleaseTrainId, ChangeNumber, SysId, CorrelationId ON ServiceNowChanges
WHEN NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.CorrelationId IS NOT OLD.CorrelationId OR (OLD.ChangeNumber IS NOT NULL AND NEW.ChangeNumber IS NOT OLD.ChangeNumber) OR (OLD.SysId IS NOT NULL AND NEW.SysId IS NOT OLD.SysId)
BEGIN SELECT RAISE(ABORT, 'A ServiceNow change request keeps its release, its number and its sys_id'); END;
CREATE TRIGGER trg_SN_ChangeClosedIsFinal BEFORE UPDATE ON ServiceNowChanges WHEN OLD.ClosedAt IS NOT NULL
BEGIN SELECT RAISE(ABORT, 'A closed ServiceNow change request is not written again'); END;
CREATE TRIGGER trg_SN_ChangeStartsPending BEFORE INSERT ON ServiceNowChanges WHEN NEW.ApprovedByUserId IS NULL AND NEW.Status <> 'Pending'
BEGIN
    SELECT RAISE(ABORT, 'This workspace requires a person to approve each ServiceNow write')
     WHERE EXISTS (SELECT 1 FROM ServiceNowWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.RequireApproval = 1);
END;
CREATE TRIGGER trg_SN_ChangeNeedsApprover BEFORE UPDATE OF Status ON ServiceNowChanges WHEN NEW.Status IN ('Approved','Applied') AND NEW.ApprovedByUserId IS NULL
BEGIN
    SELECT RAISE(ABORT, 'This workspace requires a person to approve each ServiceNow write')
     WHERE EXISTS (SELECT 1 FROM ServiceNowWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.RequireApproval = 1);
END;
CREATE TRIGGER trg_SN_ChangeAppliedNeedsApproved BEFORE UPDATE OF Status ON ServiceNowChanges WHEN NEW.Status = 'Applied' AND OLD.Status <> 'Approved'
BEGIN SELECT RAISE(ABORT, 'A ServiceNow write is applied only after it was approved'); END;
CREATE TRIGGER trg_SN_CabObservationGateIsOfTrain BEFORE INSERT ON ServiceNowCabObservations WHEN NEW.StageGateId IS NOT NULL
BEGIN
    SELECT RAISE(ABORT, 'The gate belongs to another release')
     WHERE NOT EXISTS (SELECT 1 FROM StageGates g WHERE g.Id = NEW.StageGateId AND g.ReleaseTrainId = NEW.ReleaseTrainId);
END;
CREATE TRIGGER trg_SN_CabObservationIsEvidence BEFORE UPDATE ON ServiceNowCabObservations
BEGIN SELECT RAISE(ABORT, 'A CAB observation is evidence and is never changed'); END;
CREATE TRIGGER trg_SN_ChangeSwitchedOn BEFORE UPDATE OF Status ON ServiceNowChanges WHEN NEW.Status = 'Applied'
BEGIN
    SELECT RAISE(ABORT, 'ServiceNow write-back is switched off for this workspace, so nothing is written')
     WHERE NOT EXISTS (SELECT 1 FROM ServiceNowWritebackSettings s WHERE s.WorkspaceId = NEW.WorkspaceId AND s.WriteEnabled = 1);
END;
CREATE TRIGGER trg_Ws_GitHubInstallations_Update BEFORE UPDATE OF WorkspaceId ON GitHubInstallations WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubRepositories_Update BEFORE UPDATE OF WorkspaceId, InstallationRowId ON GitHubRepositories WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.InstallationRowId IS NOT OLD.InstallationRowId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubPullRequests_Update BEFORE UPDATE OF WorkspaceId, RepositoryId ON GitHubPullRequests WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.RepositoryId IS NOT OLD.RepositoryId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubTags_Update BEFORE UPDATE OF WorkspaceId, RepositoryId ON GitHubTags WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.RepositoryId IS NOT OLD.RepositoryId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubManifests_Update BEFORE UPDATE OF WorkspaceId, ReleaseTrainId, RepositoryId ON GitHubManifests WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.ReleaseTrainId IS NOT OLD.ReleaseTrainId OR NEW.RepositoryId IS NOT OLD.RepositoryId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubManifestItems_Update BEFORE UPDATE OF WorkspaceId, ManifestId ON GitHubManifestItems WHEN NEW.WorkspaceId IS NOT OLD.WorkspaceId OR NEW.ManifestId IS NOT OLD.ManifestId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another workspace'); END;
CREATE TRIGGER trg_Ws_GitHubRepositories_Insert BEFORE INSERT ON GitHubRepositories
BEGIN
    SELECT RAISE(ABORT, 'The installation belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubInstallations i WHERE i.Id = NEW.InstallationRowId AND i.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubPullRequests_Insert BEFORE INSERT ON GitHubPullRequests
BEGIN
    SELECT RAISE(ABORT, 'The repository belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubRepositories r WHERE r.Id = NEW.RepositoryId AND r.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubTags_Insert BEFORE INSERT ON GitHubTags
BEGIN
    SELECT RAISE(ABORT, 'The repository belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubRepositories r WHERE r.Id = NEW.RepositoryId AND r.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubManifests_Insert BEFORE INSERT ON GitHubManifests
BEGIN
    SELECT RAISE(ABORT, 'The repository belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubRepositories r WHERE r.Id = NEW.RepositoryId AND r.WorkspaceId IS NOT NEW.WorkspaceId);
    SELECT RAISE(ABORT, 'The release belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM ReleaseTrains t WHERE t.Id = NEW.ReleaseTrainId AND t.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_Ws_GitHubManifestItems_Insert BEFORE INSERT ON GitHubManifestItems
BEGIN
    SELECT RAISE(ABORT, 'The manifest belongs to another workspace')
     WHERE EXISTS (SELECT 1 FROM GitHubManifests m WHERE m.Id = NEW.ManifestId AND m.WorkspaceId IS NOT NEW.WorkspaceId);
END;
CREATE TRIGGER trg_GitHub_PullRequestIdentityIsFixed BEFORE UPDATE OF Number, MergeCommitSha, MergedAt ON GitHubPullRequests
WHEN NEW.Number IS NOT OLD.Number OR NEW.MergeCommitSha IS NOT OLD.MergeCommitSha OR NEW.MergedAt IS NOT OLD.MergedAt
BEGIN SELECT RAISE(ABORT, 'A merged pull request does not change: its number, merge commit and merge time are fixed'); END;
CREATE TRIGGER trg_GitHub_ReadOnlyOnInsert BEFORE INSERT ON GitHubInstallations
WHEN EXISTS (SELECT 1 FROM json_each(NEW.GrantedPermissions) WHERE value IN ('write','admin'))
BEGIN SELECT RAISE(ABORT, 'The GitHub App is read-only: an installation that holds a write or admin permission is refused'); END;
CREATE TRIGGER trg_GitHub_ReadOnlyOnUpdate BEFORE UPDATE OF GrantedPermissions ON GitHubInstallations
WHEN EXISTS (SELECT 1 FROM json_each(NEW.GrantedPermissions) WHERE value IN ('write','admin'))
BEGIN SELECT RAISE(ABORT, 'The GitHub App is read-only: an installation that holds a write or admin permission is refused'); END;
CREATE TRIGGER trg_GitHub_ManifestIsSnapshot BEFORE UPDATE ON GitHubManifests
BEGIN SELECT RAISE(ABORT, 'A release manifest is a snapshot and never changes; build a new one'); END;
CREATE TRIGGER trg_GitHub_ManifestIsKept BEFORE DELETE ON GitHubManifests
BEGIN SELECT RAISE(ABORT, 'A release manifest is evidence and is never deleted'); END;
CREATE TRIGGER trg_GitHub_ManifestItemIsSnapshot BEFORE UPDATE ON GitHubManifestItems
BEGIN SELECT RAISE(ABORT, 'A release manifest is a snapshot and never changes; build a new one'); END;
CREATE TRIGGER trg_GitHub_ManifestItemIsKept BEFORE DELETE ON GitHubManifestItems
BEGIN SELECT RAISE(ABORT, 'A release manifest is evidence and is never deleted'); END;
CREATE TRIGGER trg_Tn_WorkspaceMembers_Insert BEFORE INSERT ON WorkspaceMembers
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WorkspaceMembers_Update BEFORE UPDATE OF TenantId ON WorkspaceMembers WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WorkspaceModules_Insert BEFORE INSERT ON WorkspaceModules
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WorkspaceModules_Update BEFORE UPDATE OF TenantId ON WorkspaceModules WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Teams_Insert BEFORE INSERT ON Teams
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Teams_Update BEFORE UPDATE OF TenantId ON Teams WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Holidays_Insert BEFORE INSERT ON Holidays
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Holidays_Update BEFORE UPDATE OF TenantId ON Holidays WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_TrainTemplates_Insert BEFORE INSERT ON TrainTemplates
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_TrainTemplates_Update BEFORE UPDATE OF TenantId ON TrainTemplates WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_CommTemplateLibrary_Insert BEFORE INSERT ON CommTemplateLibrary
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_CommTemplateLibrary_Update BEFORE UPDATE OF TenantId ON CommTemplateLibrary WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ReleaseTrains_Insert BEFORE INSERT ON ReleaseTrains
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ReleaseTrains_Update BEFORE UPDATE OF TenantId ON ReleaseTrains WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_FreezeWindows_Insert BEFORE INSERT ON FreezeWindows
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_FreezeWindows_Update BEFORE UPDATE OF TenantId ON FreezeWindows WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_SyncAlerts_Insert BEFORE INSERT ON SyncAlerts
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_SyncAlerts_Update BEFORE UPDATE OF TenantId ON SyncAlerts WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WebhookDestinations_Insert BEFORE INSERT ON WebhookDestinations
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WebhookDestinations_Update BEFORE UPDATE OF TenantId ON WebhookDestinations WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Notifications_Insert BEFORE INSERT ON Notifications
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Notifications_Update BEFORE UPDATE OF TenantId ON Notifications WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ImportJobs_Insert BEFORE INSERT ON ImportJobs
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ImportJobs_Update BEFORE UPDATE OF TenantId ON ImportJobs WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ExportJobs_Insert BEFORE INSERT ON ExportJobs
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ExportJobs_Update BEFORE UPDATE OF TenantId ON ExportJobs WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_IcsTokens_Insert BEFORE INSERT ON IcsTokens
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_IcsTokens_Update BEFORE UPDATE OF TenantId ON IcsTokens WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ConnectorState_Insert BEFORE INSERT ON ConnectorState
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ConnectorState_Update BEFORE UPDATE OF TenantId ON ConnectorState WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AuditEvents_Insert BEFORE INSERT ON AuditEvents
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_AuditEvents_Update BEFORE UPDATE OF TenantId ON AuditEvents WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ReleaseTypes_Insert BEFORE INSERT ON ReleaseTypes
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ReleaseTypes_Update BEFORE UPDATE OF TenantId ON ReleaseTypes WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ReleaseVersions_Insert BEFORE INSERT ON ReleaseVersions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ReleaseVersions_Update BEFORE UPDATE OF TenantId ON ReleaseVersions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Environments_Insert BEFORE INSERT ON Environments
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Environments_Update BEFORE UPDATE OF TenantId ON Environments WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Clients_Insert BEFORE INSERT ON Clients
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Clients_Update BEFORE UPDATE OF TenantId ON Clients WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ReleaseClientDates_Insert BEFORE INSERT ON ReleaseClientDates
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ReleaseClientDates_Update BEFORE UPDATE OF TenantId ON ReleaseClientDates WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_CatalogServices_Insert BEFORE INSERT ON CatalogServices
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_CatalogServices_Update BEFORE UPDATE OF TenantId ON CatalogServices WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_IngestKeys_Insert BEFORE INSERT ON IngestKeys
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_IngestKeys_Update BEFORE UPDATE OF TenantId ON IngestKeys WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ApiTokens_Insert BEFORE INSERT ON ApiTokens
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ApiTokens_Update BEFORE UPDATE OF TenantId ON ApiTokens WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_IdempotencyKeys_Insert BEFORE INSERT ON IdempotencyKeys
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_IdempotencyKeys_Update BEFORE UPDATE OF TenantId ON IdempotencyKeys WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Deployments_Insert BEFORE INSERT ON Deployments
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Deployments_Update BEFORE UPDATE OF TenantId ON Deployments WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_MetricSamples_Insert BEFORE INSERT ON MetricSamples
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_MetricSamples_Update BEFORE UPDATE OF TenantId ON MetricSamples WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_MetricRollups_Insert BEFORE INSERT ON MetricRollups
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_MetricRollups_Update BEFORE UPDATE OF TenantId ON MetricRollups WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ThresholdBreaches_Insert BEFORE INSERT ON ThresholdBreaches
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ThresholdBreaches_Update BEFORE UPDATE OF TenantId ON ThresholdBreaches WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_DeploymentControlActions_Insert BEFORE INSERT ON DeploymentControlActions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_DeploymentControlActions_Update BEFORE UPDATE OF TenantId ON DeploymentControlActions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ApprovalPolicies_Insert BEFORE INSERT ON ApprovalPolicies
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ApprovalPolicies_Update BEFORE UPDATE OF TenantId ON ApprovalPolicies WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Approvals_Insert BEFORE INSERT ON Approvals
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Approvals_Update BEFORE UPDATE OF TenantId ON Approvals WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WebhookSubscriptions_Insert BEFORE INSERT ON WebhookSubscriptions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WebhookSubscriptions_Update BEFORE UPDATE OF TenantId ON WebhookSubscriptions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WebhookDeliveries_Insert BEFORE INSERT ON WebhookDeliveries
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WebhookDeliveries_Update BEFORE UPDATE OF TenantId ON WebhookDeliveries WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WebhookDeliveryAttempts_Insert BEFORE INSERT ON WebhookDeliveryAttempts
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_WebhookDeliveryAttempts_Update BEFORE UPDATE OF TenantId ON WebhookDeliveryAttempts WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ChangeRequests_Insert BEFORE INSERT ON ChangeRequests
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ChangeRequests_Update BEFORE UPDATE OF TenantId ON ChangeRequests WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_CabMeetings_Insert BEFORE INSERT ON CabMeetings
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_CabMeetings_Update BEFORE UPDATE OF TenantId ON CabMeetings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AiActions_Insert BEFORE INSERT ON AiActions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_AiActions_Update BEFORE UPDATE OF TenantId ON AiActions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AiWorkspaceSettings_Insert BEFORE INSERT ON AiWorkspaceSettings
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_AiWorkspaceSettings_Update BEFORE UPDATE OF TenantId ON AiWorkspaceSettings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AiAllowancePeriods_Insert BEFORE INSERT ON AiAllowancePeriods
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_AiAllowancePeriods_Update BEFORE UPDATE OF TenantId ON AiAllowancePeriods WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AiUsageLedger_Insert BEFORE INSERT ON AiUsageLedger
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_AiUsageLedger_Update BEFORE UPDATE OF TenantId ON AiUsageLedger WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_AiCreditPacks_Insert BEFORE INSERT ON AiCreditPacks
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_EmailOutbox_Insert BEFORE INSERT ON EmailOutbox
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_EmailOutbox_Update BEFORE UPDATE OF TenantId ON EmailOutbox WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_EmailSuppressions_Insert BEFORE INSERT ON EmailSuppressions
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_EmailSuppressions_Update BEFORE UPDATE OF TenantId ON EmailSuppressions WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_NotificationPreferences_Insert BEFORE INSERT ON NotificationPreferences
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_NotificationPreferences_Update BEFORE UPDATE OF TenantId ON NotificationPreferences WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_CabMeetingSeries_Insert BEFORE INSERT ON CabMeetingSeries
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_CabMeetingSeries_Update BEFORE UPDATE OF TenantId ON CabMeetingSeries WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_InboundWebhookEndpoints_Insert BEFORE INSERT ON InboundWebhookEndpoints
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_InboundWebhookEndpoints_Update BEFORE UPDATE OF TenantId ON InboundWebhookEndpoints WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_InboundWebhookDeliveries_Insert BEFORE INSERT ON InboundWebhookDeliveries
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_InboundWebhookDeliveries_Update BEFORE UPDATE OF TenantId ON InboundWebhookDeliveries WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_JiraWritebackSettings_Insert BEFORE INSERT ON JiraWritebackSettings
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_JiraWritebackSettings_Update BEFORE UPDATE OF TenantId ON JiraWritebackSettings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_JiraWritebacks_Insert BEFORE INSERT ON JiraWritebacks
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_JiraWritebacks_Update BEFORE UPDATE OF TenantId ON JiraWritebacks WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ExecDigestSettings_Insert BEFORE INSERT ON ExecDigestSettings
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ExecDigestSettings_Update BEFORE UPDATE OF TenantId ON ExecDigestSettings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ExecDigestRecipients_Insert BEFORE INSERT ON ExecDigestRecipients
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ExecDigestRecipients_Update BEFORE UPDATE OF TenantId ON ExecDigestRecipients WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ExecDigestSends_Insert BEFORE INSERT ON ExecDigestSends
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ExecDigestSends_Update BEFORE UPDATE OF TenantId ON ExecDigestSends WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ScheduledReports_Insert BEFORE INSERT ON ScheduledReports
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ScheduledReports_Update BEFORE UPDATE OF TenantId ON ScheduledReports WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ScheduledReportRecipients_Insert BEFORE INSERT ON ScheduledReportRecipients
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ScheduledReportRecipients_Update BEFORE UPDATE OF TenantId ON ScheduledReportRecipients WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ScheduledReportSends_Insert BEFORE INSERT ON ScheduledReportSends
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ScheduledReportSends_Update BEFORE UPDATE OF TenantId ON ScheduledReportSends WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ServiceNowWritebackSettings_Insert BEFORE INSERT ON ServiceNowWritebackSettings
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ServiceNowWritebackSettings_Update BEFORE UPDATE OF TenantId ON ServiceNowWritebackSettings WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ServiceNowChanges_Insert BEFORE INSERT ON ServiceNowChanges
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_ServiceNowChanges_Update BEFORE UPDATE OF TenantId ON ServiceNowChanges WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_ServiceNowCabObservations_Insert BEFORE INSERT ON ServiceNowCabObservations
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubInstallations_Insert BEFORE INSERT ON GitHubInstallations
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubInstallations_Update BEFORE UPDATE OF TenantId ON GitHubInstallations WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubRepositories_Insert BEFORE INSERT ON GitHubRepositories
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubRepositories_Update BEFORE UPDATE OF TenantId ON GitHubRepositories WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubPullRequests_Insert BEFORE INSERT ON GitHubPullRequests
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubPullRequests_Update BEFORE UPDATE OF TenantId ON GitHubPullRequests WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubTags_Insert BEFORE INSERT ON GitHubTags
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubTags_Update BEFORE UPDATE OF TenantId ON GitHubTags WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A row cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_GitHubManifests_Insert BEFORE INSERT ON GitHubManifests
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_GitHubManifestItems_Insert BEFORE INSERT ON GitHubManifestItems
WHEN NEW.WorkspaceId IS NOT NULL AND EXISTS (SELECT 1 FROM Workspaces w WHERE w.Id = NEW.WorkspaceId AND w.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A row must belong to the tenant of its workspace'); END;
CREATE TRIGGER trg_Tn_Workspaces_Update BEFORE UPDATE OF TenantId ON Workspaces WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A workspace cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_Users_Update BEFORE UPDATE OF TenantId ON Users WHEN NEW.TenantId IS NOT OLD.TenantId
BEGIN SELECT RAISE(ABORT, 'A person cannot move to another tenant'); END;
CREATE TRIGGER trg_Tn_WorkspaceMembers_UserInsert BEFORE INSERT ON WorkspaceMembers
WHEN EXISTS (SELECT 1 FROM Users u WHERE u.Id = NEW.UserId AND u.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A person can only be a member of workspaces of their own tenant'); END;
CREATE TRIGGER trg_Tn_WorkspaceMembers_UserUpdate BEFORE UPDATE OF UserId ON WorkspaceMembers
WHEN EXISTS (SELECT 1 FROM Users u WHERE u.Id = NEW.UserId AND u.TenantId IS NOT NEW.TenantId)
BEGIN SELECT RAISE(ABORT, 'A person can only be a member of workspaces of their own tenant'); END;
CREATE TRIGGER trg_Tn_Tenants_DefaultKept BEFORE DELETE ON Tenants WHEN OLD.Id = 'default'
BEGIN SELECT RAISE(ABORT, 'The default tenant cannot be deleted'); END;
CREATE TRIGGER trg_Tn_Tenants_IdFixed BEFORE UPDATE OF Id ON Tenants WHEN NEW.Id IS NOT OLD.Id
BEGIN SELECT RAISE(ABORT, 'A tenant id never changes'); END;

-- >>> UPGRADE 028 (REOS-199, D45, D66): tenant model. INDEXES. >>>
CREATE INDEX IX_Workspaces_Tenant ON Workspaces(TenantId);
CREATE INDEX IX_Users_Tenant ON Users(TenantId);
-- <<< UPGRADE 028 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261204015145_Schema', '20261204015209_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261204033411_Schema', '10.0.12'),
    ('20261204033431_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
