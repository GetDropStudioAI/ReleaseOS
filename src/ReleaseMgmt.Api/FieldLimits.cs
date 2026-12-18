using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using ReleaseMgmt.Api.Endpoints;
using ReleaseMgmt.Api.Sync;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Provisioning;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Api;

/// <summary>
/// REOS-66 (security review SEC-D7, Q-SEC-D1): the maximum length of every string field of every JSON body the API accepts, in one table, enforced by one
/// endpoint filter on the <c>/api/v1</c> group (<see cref="Filter"/>). An over-long value is 422 <c>{guard:"FieldTooLong", field, max, message}</c> before the
/// handler runs, so nothing is written. <c>field</c> is the JSON path (<c>conditions[0].text</c>, <c>memberIds[2]</c>); lengths are in UTF-16 characters, as the
/// services' own checks count them.
///
/// The schema has no length CHECKs except the UI-state JSON (256 KB, kept by <c>SessionService</c>), so each value comes from a limit the product already has:
/// the CSV import's column limits (the other way in for the same rows), the checklist parser, the comm library, the connector and webhook checks
/// (Q-SEC-D1 lists them). A new body type or string field must be added here: <c>FieldLimitTests</c> fails for any JSON string field without a limit.
/// </summary>
public static class FieldLimits
{
    public const string Guard = "FieldTooLong";

    /// <summary>Ids: UUIDv7 text is 36 characters, trigger-made ids 32 hex; room for either.</summary>
    public const int Id = 64;
    /// <summary>Enum-like values (status, kind, scope, section, severity, format...): the longest allowed value is under 20.</summary>
    public const int Code = 40;
    /// <summary>A handle with its optional <c>@</c> (the import's handle rule: 1 to 40 of <c>A-Za-z0-9._-</c>).</summary>
    public const int Handle = 41;
    /// <summary>Names and titles: import <c>Trains.Title</c>, <c>Products.ProductName</c>, <c>Gates.GateName</c>, <c>Teams.Name</c>, <c>Holidays.Name</c> (200).</summary>
    public const int Name = 200;
    /// <summary>A runbook step's title: import <c>RunbookSteps.Title</c> (300).</summary>
    public const int StepTitle = 300;
    /// <summary>A step code: import pattern, up to 20 characters.</summary>
    public const int StepCode = 20;
    /// <summary>One line of text: a task (import <c>Tasks.Description</c> and the checklist parser, 2,000), and the reasons, notes, conditions and PIR actions written like one.</summary>
    public const int Text = ChecklistParser.MaxDescription;
    /// <summary>Long-form text: import <c>RunbookSteps.Instructions</c> and a comm template body (20,000).</summary>
    public const int LongText = CommLibraryService.MaxBody;
    /// <summary>An ITSM key: import <c>ExternalLinks.Key</c> (100).</summary>
    public const int ExternalKey = 100;
    /// <summary>Product version tag and project code: import <c>Products.VersionTag</c> and <c>Products.ProjectCode</c> (100).</summary>
    public const int Tag = 100;
    /// <summary>A URL: the connector and webhook checks (2,048).</summary>
    public const int Url = ConnectorUrlPolicy.MaxUrlLength;
    /// <summary>A pasted checklist: at most 500 lines of 2,500 characters plus line ends (the parser's own whole-paste limit).</summary>
    public const int Paste = ChecklistParser.MaxLines * (ChecklistParser.MaxLineLength + 2);

    private static readonly Dictionary<Type, Dictionary<string, int>> Table = new()
    {
        // Admin (REOS-36)
        [typeof(AiEndpoints.KeyBody)] = new() { ["Key"] = 512 },
        [typeof(AiQueryEndpoints.AskBody)] = new() { ["Question"] = 500 },   // REOS-190: the natural-language question (the service refuses more than 500 characters in words)
        [typeof(RuntimeSettingsEndpoints.KeyBody)] = new() { ["Key"] = 512 },   // REOS-212: the same key, from the Runtime settings screen; write-only
        [typeof(RuntimeSettingsEndpoints.LicenceBody)] = new() { ["Tier"] = Code },   // REOS-212: Community, Professional or Enterprise
        [typeof(DataQualityEndpoints.MuteBody)] = new() { ["FindingKey"] = 300, ["Reason"] = DataQualityOptions.MaxReasonLength },   // REOS-218: a finding key is a rule and a row id; the reason is the written note of a mute
        [typeof(TenantSecretsEndpoints.ShredBody)] = new() { ["ConfirmSlug"] = Name, ["Reason"] = 500 },   // REOS-202: the tenant's slug typed back; the key service's own reason limit (1 to 500)
        [typeof(RuntimeSettingsEndpoints.ProviderBody)] = new() { ["Provider"] = Code },   // REOS-212: anthropic or fake   // REOS-183: a provider key; write-only
        [typeof(ReleaseDraftEndpoints.DraftBody)] = new() { ["TrainId"] = Id, ["Kind"] = Code, ["TemplateId"] = Id },   // REOS-188
        [typeof(ReleaseDraftEndpoints.DraftDecisionBody)] = new() { ["Decision"] = Code, ["FinalText"] = 200_000, ["Note"] = 1000 },   // REOS-188: same limits as the AI decision
        [typeof(AiPirEndpoints.PirDraftBody)] = new() { ["TrainId"] = Id },   // REOS-192
        [typeof(AiPirEndpoints.PirDraftDecisionBody)] = new() { ["Decision"] = Code, ["FinalText"] = 200_000, ["Note"] = 1000 },   // REOS-192: same limits as the AI decision
        [typeof(RunbookDraftEndpoints.RunbookDraftBody)] = new() { ["TrainId"] = Id },   // REOS-191
        [typeof(RunbookDraftEndpoints.RunbookDecisionBody)] = new() { ["Decision"] = Code, ["FinalText"] = 200_000, ["Note"] = 1000 },   // REOS-191: same limits as the AI decision
        [typeof(AiEndpoints.DecisionBody)] = new() { ["Decision"] = Code, ["FinalText"] = 200_000, ["Note"] = 1000 },   // REOS-184: the human decision on an AI draft; the edit is as long as the draft may be
        [typeof(AdminEndpoints.PatchUser)] = new() { ["Handle"] = Handle },
        [typeof(AdminEndpoints.TeamBody)] = new() { ["Handle"] = Handle, ["Name"] = Name, ["MemberIds"] = Id },
        [typeof(AdminEndpoints.TeamPatch)] = new() { ["Name"] = Name, ["MemberIds"] = Id },
        [typeof(AdminEndpoints.HolidayBody)] = new() { ["Name"] = Name },
        // Calendar feed tokens
        [typeof(CalendarEndpoints.IcsCreateBody)] = new() { ["Scope"] = Code, ["TrainId"] = Id },
        // Close-out: PIR, actions, known issues
        [typeof(CloseoutEndpoints.SummaryBody)] = new() { ["Summary"] = LongText },
        [typeof(CloseoutEndpoints.PirActionBody)] = new() { ["Text"] = Text, ["OwnerUserId"] = Id },
        [typeof(CloseoutEndpoints.PirActionPatchBody)] = new() { ["Text"] = Text, ["OwnerUserId"] = Id },
        [typeof(CloseoutEndpoints.KnownIssueBody)] = new() { ["Title"] = Name, ["Severity"] = Code, ["Workaround"] = LongText, ["ExternalKey"] = ExternalKey },
        [typeof(CloseoutEndpoints.KnownIssuePatchBody)] = new() { ["Title"] = Name, ["Severity"] = Code, ["Workaround"] = LongText, ["ExternalKey"] = ExternalKey },
        // Communications (REOS-43..45)
        [typeof(CommDispatchEndpoints.DispatchBody)] = new() { ["TemplateId"] = Id, ["ScheduleItemId"] = Id, ["Channel"] = Code, ["Format"] = Code, ["WebhookDestinationId"] = Id, ["WebhookUrl"] = WebhookUrlPolicy.MaxUrlLength },
        [typeof(CommsEndpoints.PreviewBody)] = new() { ["TemplateId"] = Id, ["LibraryTemplateId"] = Id, ["Subject"] = CommLibraryService.MaxSubject, ["Text"] = CommLibraryService.MaxBody, ["Target"] = Code },
        [typeof(LibraryTemplateInput)] = new() { ["Name"] = Name, ["TemplateType"] = CommLibraryService.MaxType, ["Audience"] = Code, ["SubjectLine"] = CommLibraryService.MaxSubject, ["MarkdownBody"] = CommLibraryService.MaxBody },
        [typeof(TrainCommTemplateInput)] = new() { ["Audience"] = Code, ["SubjectLine"] = CommLibraryService.MaxSubject, ["MarkdownBody"] = CommLibraryService.MaxBody },
        [typeof(CopyToTrainInput)] = new() { ["LibraryTemplateId"] = Id },
        [typeof(SeedScheduleInput)] = new() { ["TemplateId"] = Id },
        // Connectors and sync (REOS-39..42)
        [typeof(ConnectorEndpoints.SettingsBody)] = new() { ["BaseUrl"] = Url },
        [typeof(ConnectorEndpoints.CredentialsBody)] = new() { ["Kind"] = Code, ["Username"] = 256, ["Secret"] = 2048 },   // ConnectorService's own limits
        [typeof(ConnectorEndpoints.LinkBody)] = new() { ["EntityType"] = Code, ["EntityId"] = Id, ["SourceSystem"] = Code, ["ExternalKey"] = ExternalKey },
        [typeof(SyncEndpoints.WebhookBody)] = new() { ["Name"] = 80, ["Url"] = WebhookUrlPolicy.MaxUrlLength, ["Kind"] = Code },   // SyncHealthService: a channel name is 1 to 80
        // CAB module (REOS-175/177): the services' own limits
        [typeof(NewChange)] = new() { ["Title"] = Name, ["ChangeType"] = Code, ["Description"] = 4000, ["RequestedByUserId"] = Id, ["ReleaseTrainId"] = Id, ["GoNoGoDecisionId"] = Id, ["RollbackNote"] = 4000 },
        [typeof(ChangePatch)] = new() { ["Title"] = Name, ["ChangeType"] = Code, ["Description"] = 4000, ["ReleaseTrainId"] = Id, ["GoNoGoDecisionId"] = Id, ["RollbackNote"] = 4000, ["Clear"] = Code },
        [typeof(CabEndpoints.DecisionBody)] = new() { ["Decision"] = Code, ["Rationale"] = 2000, ["MeetingId"] = Id },
        [typeof(CabEndpoints.MeetingBody)] = new() { ["Title"] = Name, ["ChairUserId"] = Id, ["Location"] = 200, ["Repeat"] = Code, ["AttendeeUserIds"] = Id },
        [typeof(CabEndpoints.MeetingPatchBody)] = new() { ["Title"] = Name, ["ChairUserId"] = Id, ["Location"] = 200, ["Minutes"] = 8000 },
        [typeof(CabEndpoints.AgendaBody)] = new() { ["ChangeRequestId"] = Id, ["Notes"] = 2000 },
        [typeof(CabEndpoints.AgendaPatchBody)] = new() { ["Notes"] = 2000 },
        [typeof(CabEndpoints.InviteBody)] = new() { ["UserId"] = Id, ["Role"] = Code },
        [typeof(CabEndpoints.AttendanceBody)] = new() { ["Attendance"] = Code },
        [typeof(CabEndpoints.RespondBody)] = new() { ["Response"] = Code },   // REOS-178
        [typeof(SyncDevEndpoints.RaiseBody)] = new() { ["Source"] = Code, ["Kind"] = Code, ["Key"] = Name, ["Message"] = 500, ["TrainId"] = Id },   // SyncAlertWriter keeps 500
        [typeof(SyncDevEndpoints.ConnectorBody)] = new() { ["Source"] = Code, ["BaseUrl"] = Url },
        // Freezes (REOS-33)
        [typeof(FreezeEndpoints.FreezeBody)] = new() { ["Name"] = Name, ["Kind"] = Code, ["ProductPattern"] = Name },   // a glob over product names (200)
        [typeof(FreezeEndpoints.OverrideBody)] = new() { ["TrainId"] = Id, ["RequestedByUserId"] = Id, ["Reason"] = Text },
        [typeof(FreezeEndpoints.OverrideRequestBody)] = new() { ["TrainId"] = Id, ["Reason"] = Text },
        // Governance: change record, CIs, Go/No-Go
        [typeof(GovernanceEndpoints.ChangeRecordBody)] = new()
        {
            ["Justification"] = LongText, ["ImplementationPlan"] = LongText, ["RiskImpactAnalysis"] = LongText, ["BackoutPlan"] = LongText, ["TestPlan"] = LongText, ["CommunicationPlan"] = LongText,
        },
        [typeof(GovernanceEndpoints.CiBody)] = new() { ["CiName"] = Name, ["CiExternalId"] = ExternalKey },
        [typeof(GovernanceEndpoints.ConditionBody)] = new() { ["Text"] = Text, ["OwnerUserId"] = Id },
        [typeof(GovernanceEndpoints.GoNoGoBody)] = new() { ["Decision"] = Code, ["Notes"] = Text },   // Conditions: ConditionBody above
        // Lifecycle, gates, waivers, tasks
        [typeof(LifecycleEndpoints.AdvanceRequest)] = new() { ["To"] = Code },
        [typeof(LifecycleEndpoints.CompleteRequest)] = new() { ["CloseCode"] = Code, ["Notes"] = Text },
        [typeof(LifecycleEndpoints.RehearsedRequest)] = new() { ["RunId"] = Id, ["Note"] = Text },
        [typeof(LifecycleEndpoints.WaiverRequestBody)] = new() { ["Reason"] = Text },
        [typeof(LifecycleEndpoints.AddTaskRequest)] = new() { ["Description"] = Text, ["OwnerUserId"] = Id, ["OwnerTeamId"] = Id },
        // Checklist paste (REOS-31)
        [typeof(ParserEndpoints.ParseBody)] = new() { ["Text"] = Paste, ["DefaultGateId"] = Id },
        [typeof(ParserEndpoints.CommitBody)] = new() { ["PreviewId"] = Id },
        // Exports (REOS-50)
        [typeof(CreateExportRequest)] = new() { ["Kind"] = Code, ["Format"] = Code },
        // Runs and runbook
        [typeof(RunEndpoints.StartRunBody)] = new() { ["Mode"] = Code },
        [typeof(RunEndpoints.StepActionBody)] = new() { ["Note"] = Text },
        [typeof(RunEndpoints.EndRunBody)] = new() { ["Outcome"] = Code },
        [typeof(RunbookEndpoints.CreateStepBody)] = new()
        {
            ["StepCode"] = StepCode, ["Section"] = Code, ["Title"] = StepTitle, ["Instructions"] = LongText, ["OwnerUserId"] = Id, ["OwnerTeamId"] = Id, ["BundledProductId"] = Id,
        },
        [typeof(RunbookEndpoints.PatchStepBody)] = new()
        {
            ["StepCode"] = StepCode, ["Section"] = Code, ["Title"] = StepTitle, ["Instructions"] = LongText, ["OwnerUserId"] = Id, ["OwnerTeamId"] = Id, ["BundledProductId"] = Id,
        },
        [typeof(RunbookEndpoints.DependenciesBody)] = new() { ["DependsOn"] = Id },
        // UI session state (the Ui JSON itself is held to 256 KB by the schema CHECK and SessionService)
        [typeof(SessionEndpoints.PutSessionBody)] = new() { ["ActiveTrainId"] = Id },
        // Train templates (REOS-38)
        [typeof(TemplateInput)] = new() { ["Name"] = Name, ["DefaultRiskTier"] = Code },   // Gates, Steps, Schedule, Milestones: their rows below
        [typeof(TemplateGateInput)] = new() { ["GateName"] = Name, ["GateClass"] = Code, ["RequiredBeforeStatus"] = Code, ["OwnerTeamId"] = Id },
        [typeof(TemplateTaskInput)] = new() { ["TaskDescription"] = TemplateService.MaxTaskDescription, ["OwnerTeamId"] = Id },   // REOS-122 (RT7)
        [typeof(TemplateMilestoneInput)] = new() { ["Name"] = TemplateService.MaxMilestoneName, ["OwnerTeamId"] = Id },
        // REOS-84: train milestones (the service's own limits, which the schema's CHECKs also hold)
        [typeof(MilestoneEndpoints.AddMilestoneBody)] = new() { ["Name"] = MilestoneRules.MaxName, ["OwnerUserId"] = Id, ["OwnerTeamId"] = Id, ["Note"] = MilestoneRules.MaxNote },
        [typeof(MilestoneEndpoints.PatchMilestoneBody)] = new() { ["Name"] = MilestoneRules.MaxName, ["OwnerUserId"] = Id, ["OwnerTeamId"] = Id, ["Note"] = MilestoneRules.MaxNote, ["Reason"] = MilestoneSlipRules.MaxReason },
        [typeof(MilestoneEndpoints.AddDependencyBody)] = new() { ["DependsOnMilestoneId"] = Id },   // REOS-216
        // REOS-83: add a user ahead of first sign-in (email as Users.Email, import limit)
        [typeof(WorkspaceAdminEndpoints.NewWorkspace)] = new() { ["Name"] = WorkspaceService.MaxNameLength, ["Slug"] = WorkspaceMembersService.MaxSlugLength, ["Region"] = WorkspaceService.MaxRegionLength },   // REOS-106
        [typeof(ProvisionTenantRequest)] = new() { ["Name"] = TenantProvisioningService.MaxNameLength, ["Slug"] = TenantProvisioningService.MaxSlugLength, ["Region"] = 8, ["AdminEmail"] = UserCreationService.MaxEmailLength, ["AdminName"] = TenantProvisioningService.MaxNameLength },   // REOS-221: tenant provisioning
        [typeof(WorkspaceAdminEndpoints.NewMember)] = new() { ["Email"] = UserCreationService.MaxEmailLength, ["DisplayName"] = UserCreationService.MaxNameLength, ["Role"] = Code },
        [typeof(WorkspaceAdminEndpoints.RoleBody)] = new() { ["Role"] = Code },
        [typeof(UserCreationEndpoints.NewUser)] = new() { ["Email"] = UserCreationService.MaxEmailLength, ["DisplayName"] = UserCreationService.MaxNameLength, ["Role"] = Code, ["Handle"] = Handle },
        // REOS-81: a train's products and gates
        [typeof(PlanStructureEndpoints.ProductBody)] = new() { ["Name"] = Name, ["VersionTag"] = Tag, ["ProjectCode"] = Tag },
        [typeof(PlanStructureEndpoints.NewGateBody)] = new() { ["GateName"] = Name, ["GateClass"] = Code, ["RequiredBeforeStatus"] = Code, ["OwnerUserId"] = Id, ["OwnerTeamId"] = Id },
        [typeof(PlanStructureEndpoints.PatchGateBody)] = new() { ["GateName"] = Name, ["GateClass"] = Code, ["RequiredBeforeStatus"] = Code, ["OwnerUserId"] = Id, ["OwnerTeamId"] = Id, ["Status"] = Code },
        // REOS-80: new train (blank, from template, copy). Dates and timestamps are ISO strings, well under Code.
        [typeof(NewTrainInput)] = new()
        {
            ["Title"] = Name, ["TargetReleaseDate"] = Code, ["RiskTier"] = Code, ["TemplateId"] = Id, ["WindowStartsAt"] = Code, ["WindowEndsAt"] = Code,
            ["OwnerUserId"] = Id, ["OwnerTeamId"] = Id, ["ReleaseBranch"] = ReleaseModelLimits.MaxBranch, ["OnCallUserId"] = Id, ["OnCallTeamId"] = Id, ["ReleaseTypeId"] = Id, ["EnvironmentIds"] = Id, ["ReleaseVersionId"] = Id,
        },
        [typeof(NewProductInput)] = new() { ["ProductName"] = Name, ["VersionTag"] = Tag, ["ProjectCode"] = Tag, ["ServiceKey"] = ReleaseModelLimits.MaxServiceKey },
        [typeof(CloneTrainInput)] = new() { ["Title"] = Name, ["TargetReleaseDate"] = Code, ["RiskTier"] = Code },
        [typeof(TemplateStepInput)] = new() { ["StepCode"] = StepCode, ["Section"] = Code, ["Title"] = StepTitle, ["OwnerTeamId"] = Id },
        [typeof(TemplateScheduleInput)] = new() { ["LibraryTemplateId"] = Id },
        // REOS-107: the release model, workspace key prefix and release types (RT1)
        [typeof(ReleasePatch)] = new()
        {
            ["OwnerUserId"] = Id, ["OwnerTeamId"] = Id, ["ReleaseBranch"] = ReleaseModelLimits.MaxBranch, ["OnCallUserId"] = Id, ["OnCallTeamId"] = Id, ["ReleaseTypeId"] = Id, ["EnvironmentIds"] = Id,
        },
        [typeof(ReleaseModelEndpoints.KeyPrefixBody)] = new() { ["KeyPrefix"] = ReleaseKeys.MaxPrefix },
        [typeof(NewReleaseType)] = new() { ["Name"] = ReleaseModelLimits.MaxReleaseTypeName, ["DefaultTemplateId"] = Id },
        [typeof(ReleaseTypePatch)] = new() { ["Name"] = ReleaseModelLimits.MaxReleaseTypeName, ["DefaultTemplateId"] = Id },
        // REOS-117 (RT2): versions, a release joining one, and the next release of a chain
        [typeof(ReleaseModelEndpoints.VersionNameBody)] = new() { ["Name"] = ReleaseModelLimits.MaxVersionName },
        [typeof(ReleaseModelEndpoints.TrainVersionBody)] = new() { ["VersionId"] = Id },
        [typeof(NextReleaseInput)] = new() { ["ReleaseTypeId"] = Id, ["Title"] = Name, ["TargetReleaseDate"] = Code },
        // REOS-118 (RT3): clients
        [typeof(NewClient)] = new() { ["Name"] = ReleaseModelLimits.MaxClientName, ["Segment"] = Code, ["CertEnvironmentId"] = Id },
        [typeof(ClientPatch)] = new() { ["Name"] = ReleaseModelLimits.MaxClientName, ["Segment"] = Code, ["CertEnvironmentId"] = Id },
        // REOS-119 (RT4): client dates (yyyy-MM-dd; the parser refuses anything else, the limit keeps a long body out)
        [typeof(ClientDatePatch)] = new() { ["OfferedDate"] = Code, ["ChosenDate"] = Code },
        // REOS-109: environments, the service catalog and a product's link to it
        [typeof(NewEnvironment)] = new() { ["Name"] = ReleaseModelLimits.MaxEnvironmentName, ["Kind"] = Code, ["Region"] = ReleaseModelLimits.MaxRegion, ["ControlWebhookDestinationId"] = Id },
        [typeof(EnvironmentPatch)] = new() { ["Name"] = ReleaseModelLimits.MaxEnvironmentName, ["Kind"] = Code, ["Region"] = ReleaseModelLimits.MaxRegion, ["ControlWebhookDestinationId"] = Id, ["Clear"] = Code },
        [typeof(NewCatalogService)] = new() { ["ServiceKey"] = ReleaseModelLimits.MaxServiceKey, ["Name"] = ReleaseModelLimits.MaxServiceName, ["OwnerTeamId"] = Id, ["Repository"] = ReleaseModelLimits.MaxRepository, ["ProjectCode"] = ReleaseModelLimits.MaxProjectCode },
        [typeof(CatalogServicePatch)] = new() { ["Name"] = ReleaseModelLimits.MaxServiceName, ["OwnerTeamId"] = Id, ["Repository"] = ReleaseModelLimits.MaxRepository, ["ProjectCode"] = ReleaseModelLimits.MaxProjectCode },
        [typeof(ProductServiceLink)] = new() { ["ServiceId"] = Id, ["ServiceKey"] = ReleaseModelLimits.MaxServiceKey },
        // REOS-110: API keys and the push ingest API (an event message is 2,000 characters, the schema's CHECK)
        [typeof(DeploymentEndpoints.IngestKeyBody)] = new() { ["Name"] = ReleaseModelLimits.MaxKeyName },
        [typeof(ApiTokenEndpoints.CreateBody)] = new() { ["Name"] = ReleaseModelLimits.MaxKeyName, ["Scopes"] = 20 },   // REOS-162
        [typeof(WebhookEndpoints.CreateBody)] = new() { ["Name"] = ReleaseModelLimits.MaxKeyName, ["Url"] = Url, ["EventTypes"] = Code },   // REOS-164: the longest event key is under 30
        [typeof(WebhookEndpoints.UpdateBody)] = new() { ["Name"] = ReleaseModelLimits.MaxKeyName, ["Url"] = Url, ["EventTypes"] = Code },
        [typeof(InboundWebhookEndpoints.CreateBody)] = new() { ["Name"] = ReleaseModelLimits.MaxKeyName, ["Source"] = Code },   // REOS-166
        [typeof(JiraWritebackEndpoints.ApproveBody)] = new() { ["Ids"] = Id, ["TrainId"] = Id },   // REOS-168
        [typeof(JiraWritebackEndpoints.ApiTokenBody)] = new() { ["Email"] = 256, ["Token"] = 2048 },   // the same bounds JiraWritebackService.SetApiTokenAsync checks
        [typeof(JiraWritebackEndpoints.ExchangeBody)] = new() { ["Code"] = 2048, ["RedirectUri"] = 2048, ["State"] = 2048, ["SiteUrl"] = 2048 },
        [typeof(ServiceNowWritebackEndpoints.SettingsBody)] = new() { ["ChangeType"] = 20, ["ChangeModel"] = 64, ["StandardTemplateId"] = 64, ["CabGateName"] = 100 },   // REOS-169
        [typeof(ServiceNowWritebackEndpoints.RequestBody)] = new() { ["TrainId"] = Id },
        [typeof(ServiceNowWritebackEndpoints.ApproveBody)] = new() { ["Ids"] = Id, ["TrainId"] = Id },
        [typeof(ServiceNowWritebackEndpoints.ClientBody)] = new() { ["ClientId"] = 256, ["ClientSecret"] = 2048 },   // the same bounds ServiceNowWritebackService.SetClientCredentialsAsync checks
        [typeof(Microsoft365Endpoints.SettingsBody)] = new() { ["EntraTenantId"] = 64, ["ClientId"] = 64, ["CalendarId"] = 400, ["CalendarLabel"] = 200, ["TeamId"] = 64, ["ChannelId"] = 200, ["ChannelLabel"] = 200 },   // REOS-172
        [typeof(Microsoft365Endpoints.SecretBody)] = new() { ["ClientSecret"] = 2048 },   // the same bound Microsoft365Service.SetClientSecretAsync checks
        [typeof(Microsoft365Endpoints.ExchangeBody)] = new() { ["Code"] = 4096, ["RedirectUri"] = 2048, ["State"] = 2048 },
        [typeof(Microsoft365Endpoints.AnnounceBody)] = new() { ["TrainId"] = Id, ["Title"] = 300, ["Text"] = 4000 },   // twice the limits the service enforces after trimming control characters
        [typeof(Microsoft365Endpoints.ApproveBody)] = new() { ["Ids"] = Id, ["Target"] = 20 },
        [typeof(GitHubProtectionEndpoints.ConnectBody)] = new() { ["PrivateKey"] = 16_384, ["WebhookSecret"] = 256 },   // REOS-171: the bound GitHubProtectionService.ConnectAsync checks
        [typeof(GitHubProtectionEndpoints.RuleBody)] = new() { ["RepositoryId"] = Id, ["EnvironmentName"] = 255, ["GateName"] = 100 },
        [typeof(StartTrialRequest)] = new() { ["PlanKey"] = 40 },   // REOS-203: a plan key from the price list (the service refuses an unknown one)
        [typeof(SubscribeRequest)] = new() { ["PlanKey"] = 40, ["Interval"] = 20 },
        [typeof(ChangePlanRequest)] = new() { ["PlanKey"] = 40 },
        [typeof(BuyCreditPackRequest)] = new() { ["PackKey"] = 40, ["WorkspaceId"] = 64 },
        [typeof(OpenOffboardingRequest)] = new() { ["Reason"] = 500 },   // REOS-205: matches the column's CHECK
        [typeof(StepRequest)] = new() { ["Note"] = 500 },
        [typeof(DeletionRequest)] = new() { ["Confirmation"] = 100 },   // the organisation's short name (at most 40)
        [typeof(HoldRequest)] = new() { ["Scope"] = 10, ["Reference"] = 200, ["Reason"] = 500 },
        [typeof(ReleaseHoldRequest)] = new() { ["Note"] = 500 },
        [typeof(SlackEndpoints.ConnectBody)] = new() { ["BotToken"] = 300, ["SigningSecret"] = 128 },   // REOS-173: the bound SlackConnectionService.ConnectAsync checks
        [typeof(SlackEndpoints.ChannelsBody)] = new() { ["AnnouncementChannelId"] = 32, ["AnnouncementChannelName"] = 101, ["StatusChannelId"] = 32, ["StatusChannelName"] = 101 },
        [typeof(SlackEndpoints.LinkBody)] = new() { ["SlackUserId"] = 32, ["UserId"] = Id },
        [typeof(SlackEndpoints.MessageBody)] = new() { ["Kind"] = Code, ["Text"] = 2800, ["SubjectType"] = Code, ["SubjectId"] = Id, ["ConfirmChannelId"] = 32 },
        [typeof(InboundWebhookEndpoints.RenameBody)] = new() { ["Name"] = ReleaseModelLimits.MaxKeyName },
        [typeof(EmailEndpoints.PreferenceBody)] = new() { ["Category"] = Code, ["Channel"] = Code, ["Mode"] = Code },   // REOS-167
        [typeof(EmailEndpoints.CredentialBody)] = new() { ["Value"] = 512 },   // a password or API key; write-only
        [typeof(EmailEndpoints.SuppressionBody)] = new() { ["Address"] = 320, ["Detail"] = 500 },
        [typeof(ExecDigestEndpoints.SettingsBody)] = new() { ["Scope"] = Code, ["SendTime"] = 5, ["ZoneId"] = 64, ["Subject"] = 150 },   // REOS-214: the bounds the schema and ExecDigestService check
        [typeof(ExecDigestEndpoints.RecipientBody)] = new() { ["UserId"] = Id, ["Address"] = 320 },
        [typeof(ScheduledReportEndpoints.ScheduleBody)] = new() { ["Name"] = 100, ["ReportKey"] = 40, ["Section"] = 40, ["Format"] = Code, ["Frequency"] = Code, ["RunOn"] = 10, ["SendTime"] = 5, ["ZoneId"] = 64, ["Subject"] = 150 },   // REOS-217: the bounds the schema and ScheduledReportService check (the filters' own keys and values are checked there: 40 and 200)
        [typeof(ScheduledReportEndpoints.PauseBody)] = new() { ["Reason"] = 300 },
        [typeof(ScheduledReportEndpoints.RecipientBody)] = new() { ["UserId"] = Id, ["Address"] = 320 },
        [typeof(GitHubEndpoints.KeyBody)] = new() { ["PrivateKey"] = 16384 },   // REOS-170: the bound GitHubAppService.SaveAppKeyAsync checks
        [typeof(GitHubEndpoints.RepositoryBody)] = new() { ["InstallationId"] = Id, ["FullName"] = 140 },
        [typeof(GitHubEndpoints.ManifestBody)] = new() { ["RepositoryId"] = Id, ["FromTag"] = 255, ["ToTag"] = 255 },
        [typeof(SsoAdminEndpoints.SecretBody)] = new() { ["Secret"] = 2000 },   // REOS-200: write-only; the bound TenantSsoService checks too
        [typeof(SsoAdminEndpoints.MetadataBody)] = new() { ["Xml"] = 500_000 },
        [typeof(SsoAdminEndpoints.CertificateBody)] = new() { ["Pem"] = 8000 },
        [typeof(SsoAdminEndpoints.MappingBody)] = new() { ["Group"] = 255, ["Role"] = 40 },
        [typeof(SsoAdminEndpoints.TokenBody)] = new() { ["Name"] = 100 },
        [typeof(ReleaseMgmt.Infrastructure.Sso.SaveProviderRequest)] = new() { ["Protocol"] = 10, ["DisplayName"] = 100, ["Issuer"] = 500, ["ClientId"] = 300, ["SsoUrl"] = 1000, ["GroupClaim"] = 200, ["DefaultWorkspaceId"] = Id },
        [typeof(IngestDeployment)] = new()
        {
            ["ExternalId"] = ReleaseModelLimits.MaxExternalId, ["ServiceKey"] = ReleaseModelLimits.MaxServiceKey, ["Environment"] = ReleaseModelLimits.MaxEnvironmentName,
            ["ReleaseVersion"] = ReleaseModelLimits.MaxReleaseVersion, ["Strategy"] = Code, ["State"] = Code, ["ReleaseKey"] = 20,
        },
        [typeof(DeploymentEndpoints.IngestEventsBody)] = new() { ["DeploymentExternalId"] = ReleaseModelLimits.MaxExternalId },
        [typeof(ReleaseMgmt.Api.PublicApi.DeploymentsNative.EventsBody)] = new() { ["DeploymentExternalId"] = ReleaseModelLimits.MaxExternalId },   // REOS-161
        [typeof(IngestEvent)] = new() { ["Level"] = Code, ["Message"] = ReleaseModelLimits.MaxEventMessage, ["ExternalId"] = ReleaseModelLimits.MaxExternalId },
        // REOS-111/112: metric samples, control calls and run pause (a reason is 500 characters, the schema's CHECK)
        [typeof(DeploymentOpsEndpoints.IngestMetricsBody)] = new() { ["DeploymentExternalId"] = ReleaseModelLimits.MaxExternalId },
        [typeof(IngestSample)] = new() { ["Series"] = Code },
        [typeof(ControlRequest)] = new() { ["Reason"] = 500 },
        [typeof(DeploymentOpsEndpoints.PauseBody)] = new() { ["Reason"] = 500 },
        // REOS-113: approval policies, requests and decisions, and declining an exception (notes are 2,000 characters, the schema's CHECK)
        [typeof(NewPolicy)] = new() { ["Name"] = 100, ["EnvironmentKind"] = Code, ["MinRiskTier"] = Code },
        [typeof(PolicyPatch)] = new() { ["Name"] = 100, ["EnvironmentKind"] = Code, ["MinRiskTier"] = Code, ["Clear"] = Code },
        [typeof(SeatInput)] = new() { ["Label"] = 100, ["Kind"] = Code, ["Value"] = Id },
        [typeof(NewApproval)] = new() { ["TrainId"] = Id, ["EnvironmentId"] = Id },
        [typeof(DecideRequest)] = new() { ["Seat"] = 100, ["Decision"] = Code, ["Note"] = 2000 },
        [typeof(ApprovalEndpoints.DeclineBody)] = new() { ["Note"] = 2000 },
        [typeof(ApprovalEndpoints.OverrideDeclineBody)] = new() { ["TrainId"] = Id, ["RequestedByUserId"] = Id, ["Note"] = 2000 },
    };

    /// <summary>Every body type with a row in the table (for the completeness test and the documentation table).</summary>
    public static IReadOnlyCollection<Type> Types => Table.Keys;

    /// <summary>The limit of one property of a body type, or null when it has none.</summary>
    public static int? Max(Type type, string property) => Table.TryGetValue(type, out var t) && t.TryGetValue(property, out var m) ? m : null;

    public static bool Covers(Type type) => Table.ContainsKey(type);

    public sealed record TooLong(string Field, int Max, int Length);

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Props = new();

    /// <summary>The first string field of <paramref name="body"/> (walked in declaration order, into nested bodies and lists) that is longer than its limit.</summary>
    public static TooLong? FirstTooLong(object? body, string path = "")
    {
        if (body is null || !Table.TryGetValue(body.GetType(), out var limits)) return null;
        foreach (var p in Props.GetOrAdd(body.GetType(), t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(x => x.CanRead && x.GetIndexParameters().Length == 0).ToArray()))
        {
            var value = p.GetValue(body);
            if (value is null) continue;
            var field = path + JsonNamingPolicy.CamelCase.ConvertName(p.Name);
            limits.TryGetValue(p.Name, out var max);
            switch (value)
            {
                case string s:
                    if (max > 0 && s.Length > max) return new(field, max, s.Length);
                    break;
                case IEnumerable<string> items:
                    var i = 0;
                    foreach (var s in items)
                    {
                        if (max > 0 && s is not null && s.Length > max) return new($"{field}[{i}]", max, s.Length);
                        i++;
                    }
                    break;
                case IEnumerable list when value is not JsonElement:
                    var j = 0;
                    foreach (var item in list)
                    {
                        if (FirstTooLong(item, $"{field}[{j}].") is { } bad) return bad;
                        j++;
                    }
                    break;
                default:
                    if (FirstTooLong(value, field + ".") is { } nested) return nested;
                    break;
            }
        }
        return null;
    }

    public static IResult Refuse(TooLong t) => Results.Json(new
    {
        guard = Guard,
        field = t.Field,
        max = t.Max,
        message = $"{t.Field} is {t.Length:N0} characters long; at most {t.Max:N0} are allowed",
    }, statusCode: StatusCodes.Status422UnprocessableEntity);

    /// <summary>
    /// The endpoint filter (added to the <c>/api/v1</c> group in Program.cs). At build time it finds the handler's parameters whose type has a row in the table
    /// (the bound JSON body); an endpoint without one gets no filter at all.
    /// </summary>
    public static EndpointFilterDelegate Filter(EndpointFilterFactoryContext ctx, EndpointFilterDelegate next)
    {
        var bodies = ctx.MethodInfo.GetParameters().Select((p, i) => (p, i)).Where(x => Covers(x.p.ParameterType)).Select(x => x.i).ToArray();
        if (bodies.Length == 0) return next;
        return async inv =>
        {
            foreach (var i in bodies)
                if (FirstTooLong(inv.Arguments[i]) is { } bad) return Refuse(bad);
            return await next(inv);
        };
    }
}
