# Parity-only oracle cases (REOS-198). NOT a standalone script: tests/reference/test_parity.py runs this file in test_schema.py's own namespace
# (db_fresh, check, assert_true, NOW) after the last oracle case, on BOTH engines, so each case carries the same SQLite-specified expectation.
# Why a separate file: other stories append their cases at the end of test_schema.py (upgrades 024, 025 ...); keeping these apart avoids merge conflicts
# and keeps test_schema.py at the 971 cases CLAUDE.md names. Each case below proves one trigger that no case in test_schema.py reached
# (the trigger's UPDATE OF / INSERT twin of a rule the oracle proves through another statement, and a few append-only / cascade rules).
print("Parity cases (REOS-198): the remaining workspace-boundary, train-boundary and append-only rules")
dp = db_fresh()
dp.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','Payments EU','payments-eu','{NOW}');
INSERT INTO Teams(Id,Handle,Name) VALUES('tm1','ops','Ops');
INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tm2','ops','Ops EU','w2');
INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind,WorkspaceId) VALUES('h2','EU','hooks.example.com','CfDJ8EU','{'e' * 64}','Generic','w2');
INSERT INTO TrainTemplates(Id,Name) VALUES('tp1','Monthly');
INSERT INTO TrainTemplates(Id,Name,WorkspaceId) VALUES('tp2','Monthly','w2');
INSERT INTO CommTemplateLibrary(Id,TemplateType,Name,Audience,SubjectLine,MarkdownBody,WorkspaceId) VALUES('lib1','Tminus28','T-28','All','s','b','default');
INSERT INTO CommTemplateLibrary(Id,TemplateType,Name,Audience,SubjectLine,MarkdownBody,WorkspaceId) VALUES('lib2','Tminus28','T-28','All','s','b','w2');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('t2','EU R1','2026-11-30','{NOW}','{NOW}','w2');
INSERT INTO BundledProducts(Id,ReleaseTrainId,ProductName,VersionTag,ProjectCode) VALUES('p9','t2','EU API','1.0.0','EU');
INSERT INTO StageGates(Id,ReleaseTrainId,GateName,SequenceOrder,OffsetDays,DueOn,OwnerUserId,LastChangedByUserId) VALUES('gw','t2','Readiness',1,3,'2026-11-25','rte','rte');
INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('s9','t2','R-001','EU deploy','rte','2026-11-30T02:00:00Z',10);
INSERT INTO FreezeWindows(Id,Name,StartsAt,EndsAt,CreatedByUserId,WorkspaceId) VALUES('f2','EU freeze','2026-10-01T00:00:00Z','2026-12-31T00:00:00Z','rm','w2');
INSERT INTO Environments(Id,Name,Kind,CreatedAt,WorkspaceId) VALUES('e1','UAT','Staging','{NOW}','default');
INSERT INTO Environments(Id,Name,Kind,CreatedAt,WorkspaceId) VALUES('ew','UAT','Staging','{NOW}','w2');
INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt,WorkspaceId) VALUES('svw','eu-api','EU API','{NOW}','w2');
INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt,WorkspaceId) VALUES('sv1','api','API','{NOW}','default');
INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES('r1','t1','Rehearsal','{NOW}','rte');
INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES('r2','t2','Rehearsal','{NOW}','rte');
INSERT INTO StepExecutions(Id,RunId,StepId) VALUES('e1','r1','s1');
INSERT INTO ExportJobs(Id,Kind,ReleaseTrainId,FileName,RequestedByUserId,CreatedAt) VALUES('x1','Csv','t1','a.csv','rte','{NOW}');
INSERT INTO ImportJobs(Id,Kind,ReleaseTrainId,FileName,Sha256,RowCount,Status,UploadedByUserId,CreatedAt) VALUES('i1','Tasks','t1','f.csv','x',1,'Previewed','rte','{NOW}');
INSERT INTO MetricSnapshots(ExportJobId,ReleaseTrainId,MetricKey,Value,CapturedAt) VALUES('x1','t1','lead_time',1,'{NOW}');
INSERT INTO Blockers(Id,ReleaseTrainId,StageGateId,Title,Severity,RaisedAt) VALUES('b1','t1','g1','x','High','{NOW}');
INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn) VALUES('m1','t1','UAT','2026-10-21');
INSERT INTO TemplateGates(Id,TemplateId,GateName,SequenceOrder,OffsetDays,RequiredBeforeStatus,OwnerTeamId) VALUES('tg1','tp1','CAB',1,2,'Gated','tm1');
INSERT INTO TemplateSteps(Id,TemplateId,StepCode,Section,Title,OffsetMinutes,PlannedDurationMin,OwnerTeamId) VALUES('ts1','tp1','R-1','Deploy','x',0,5,'tm1');
INSERT INTO TemplateCommSchedule(Id,TemplateId,LibraryTemplateId,OffsetDays) VALUES('tc1','tp1','lib1',-28);
INSERT INTO CommTemplates(Id,ReleaseTrainId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('ct1','t1','Tminus28','All','s','b');
INSERT INTO CommTemplates(Id,ReleaseTrainId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('ct2','t2','Tminus28','All','s','b');
INSERT INTO CommSchedule(Id,ReleaseTrainId,CommTemplateId,DueAt) VALUES('cs1','t1','ct1','{NOW}');
INSERT INTO TrainEnvironments(ReleaseTrainId,EnvironmentId) VALUES('t1','e1');
INSERT INTO ConnectorState(SourceSystem,BaseUrl,WorkspaceId) VALUES('Jira','https://a.example','default');
INSERT INTO Notifications(Id,UserId,Kind,EntityType,EntityId,Message,CreatedAt) VALUES('n1','rte','GateEntered','StageGate','g1','m','{NOW}');
INSERT INTO IcsTokens(Id,UserId,TokenSha256,CreatedAt) VALUES('ic1','rte','{'a' * 64}','{NOW}');
INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('sa1','Jira','NotFound','fp1','x','{NOW}','{NOW}');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rte','RTE','{NOW}');
INSERT INTO ExecDigestSettings(WorkspaceId,Enabled,Scope,WeekDay,SendTime,ZoneId,Subject,SenderUserId,EnabledAt) VALUES('w2',0,'Workspace',1,'08:00','UTC','Weekly digest','rte',NULL);
INSERT INTO Deployments(Id,ExternalId,CatalogServiceId,EnvironmentId,ReleaseTrainId,ReleaseVersion,CreatedAt,UpdatedAt) VALUES('d1','ci-1','sv1','e1','t1','4.5.0','{NOW}','{NOW}');
INSERT INTO MetricRollups(DeploymentId,Series,BucketAt,Samples) VALUES('d1','Canary','2026-09-01T10:00:00Z',1);
INSERT INTO AiAllowancePeriods(Id,WorkspaceId,PeriodStart,PeriodEnd,IncludedMicroUsd,SoftCapPercent,ChatSharePercent,OpenedAt) VALUES('ap1','default','2026-10-01','2026-11-01',1000000,80,50,'{NOW}');
INSERT INTO AiCreditPacks(Id,WorkspaceId,PeriodId,MicroUsd,Source,GrantedAt) VALUES('cp1','default','ap1',500,'Manual','{NOW}');
INSERT INTO ApprovalPolicies(Id,Name,CreatedAt) VALUES('pol1','Production','{NOW}');
INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue,DueHours,SortOrder) VALUES('rq1','pol1','Security reviewer','Team','tm1',24,1);
INSERT INTO GateTransitions(StageGateId,FromStatus,ToStatus,OccurredAt) VALUES('g1','Pending','InProgress','{NOW}');
""")
WS = "cannot move to another workspace"
TR = "cannot move to another train"
# a row stays in its workspace
check(dp, "UPDATE CommTemplateLibrary SET WorkspaceId='default' WHERE Id='lib2'", False, "a library template moved to another workspace", expect=WS)
check(dp, "UPDATE WebhookDestinations SET WorkspaceId='default' WHERE Id='h2'", False, "a webhook destination moved to another workspace", expect=WS)
check(dp, "UPDATE FreezeWindows SET WorkspaceId='default' WHERE Id='f2'", False, "a freeze window moved to another workspace", expect=WS)
check(dp, "UPDATE ConnectorState SET WorkspaceId='w2' WHERE SourceSystem='Jira'", False, "a connector moved to another workspace", expect=WS)
check(dp, "UPDATE Notifications SET WorkspaceId='w2' WHERE Id='n1'", False, "a notification moved to another workspace", expect=WS)
check(dp, "UPDATE IcsTokens SET WorkspaceId='w2' WHERE Id='ic1'", False, "a calendar token moved to another workspace", expect=WS)
check(dp, "UPDATE SyncAlerts SET WorkspaceId='w2' WHERE Id='sa1'", False, "an alert moved to another workspace", expect=WS)
check(dp, "UPDATE ExportJobs SET WorkspaceId='w2' WHERE Id='x1'", False, "an export moved to another workspace", expect=WS)
check(dp, "UPDATE ImportJobs SET WorkspaceId='w2' WHERE Id='i1'", False, "an import moved to another workspace", expect=WS)
# a row stays in its train, and points only at things of its own train or workspace
check(dp, "UPDATE RunbookRuns SET ReleaseTrainId='t2' WHERE Id='r1'", False, "a run moved to another train", expect=TR)
check(dp, "UPDATE RunbookSteps SET ReleaseTrainId='t2' WHERE Id='s1'", False, "a step moved to another train", expect=TR)
check(dp, "UPDATE StepDependencies SET DependsOnStepId='s9' WHERE StepId='s2'", False, "a step made to depend on another train's step", expect="step belongs to another train")
check(dp, "UPDATE StepExecutions SET StepId='s9' WHERE Id='e1'", False, "an execution pointed at another train's step", expect="step belongs to another train")
check(dp, "UPDATE Blockers SET StageGateId='gw' WHERE Id='b1'", False, "a blocker moved to another train's gate", expect="gate belongs to another train")
check(dp, "UPDATE TrainMilestones SET OwnerTeamId='tm2' WHERE Id='m1'", False, "a milestone handed to another workspace's team", expect="team belongs to another workspace")
check(dp, "UPDATE ExportJobs SET ReleaseTrainId='t2' WHERE Id='x1'", False, "an export pointed at another workspace's train", expect="train belongs to another workspace")
check(dp, "UPDATE MetricSnapshots SET ReleaseTrainId='t2' WHERE ExportJobId='x1'", False, "a snapshot pointed at another workspace's train", expect="train belongs to another workspace")
check(dp, "UPDATE TemplateGates SET OwnerTeamId='tm2' WHERE Id='tg1'", False, "a template gate handed to another workspace's team", expect="team belongs to another workspace")
check(dp, "UPDATE TemplateSteps SET OwnerTeamId='tm2' WHERE Id='ts1'", False, "a template step handed to another workspace's team", expect="team belongs to another workspace")
check(dp, "INSERT INTO TemplateSteps(Id,TemplateId,StepCode,Section,Title,OffsetMinutes,PlannedDurationMin,OwnerTeamId) VALUES('ts2','tp1','R-2','Deploy','x',0,5,'tm2')", False, "a template step born owned by another workspace's team", expect="team belongs to another workspace")
check(dp, "UPDATE TemplateCommSchedule SET LibraryTemplateId='lib2' WHERE Id='tc1'", False, "a template schedules another workspace's library template", expect="library template belongs to another workspace")
check(dp, "UPDATE CommTemplates SET LibraryTemplateId='lib2' WHERE Id='ct1'", False, "a train message copied from another workspace's library", expect="library template belongs to another workspace")
check(dp, "UPDATE CommSchedule SET CommTemplateId='ct2' WHERE Id='cs1'", False, "a schedule pointed at another train's message", expect="communication template belongs to another train")
check(dp, "UPDATE TrainEnvironments SET EnvironmentId='ew' WHERE ReleaseTrainId='t1'", False, "a release moved to another workspace's environment", expect="environment belongs to another workspace")
check(dp, "INSERT INTO Environments(Id,Name,Kind,CreatedAt,ControlWebhookDestinationId) VALUES('e3','Prod','Production',?,'h2')", False, "an environment born with another workspace's control webhook", (NOW,), expect="webhook destination belongs to another workspace")
check(dp, "INSERT INTO Teams(Id,Handle,Name,WebhookDestinationId) VALUES('tm9','sre','SRE','h2')", False, "a team born with another workspace's channel", expect="webhook destination belongs to another workspace")
check(dp, "INSERT INTO ReleaseTypes(Id,Name,DefaultTemplateId) VALUES('ty9','CERT','tp2')", False, "a release type born with another workspace's template", expect="template belongs to another workspace")
check(dp, "INSERT INTO BundledProducts(Id,ReleaseTrainId,ProductName,VersionTag,ProjectCode,CatalogServiceId) VALUES('p7','t1','x','1.0.0','X','svw')", False, "a product born linked to another workspace's catalog service", expect="catalog service belongs to another workspace")
check(dp, "INSERT INTO ExportJobs(Id,Kind,ReleaseTrainId,FileName,RequestedByUserId,CreatedAt) VALUES('x9','Csv','t2','a.csv','rte',?)", False, "an export born pointing at another workspace's train", (NOW,), expect="train belongs to another workspace")
check(dp, "UPDATE CatalogServices SET OwnerTeamId='tm2' WHERE Id='sv1'", False, "a service handed to another workspace's team", expect="team belongs to another workspace")
# the executive digest's sender must be a member, also after the row exists
check(dp, "UPDATE ExecDigestSettings SET SenderUserId='dev' WHERE WorkspaceId='w2'", False, "the digest sender swapped for someone outside the workspace", expect="not a member of this workspace")
# append-only logs and immutable decisions
check(dp, "UPDATE GateTransitions SET ToStatus='Certified' WHERE StageGateId='g1'", False, "edit a gate transition", expect="append-only")
dp.execute("INSERT INTO GoNoGoDecisions(Id,ReleaseTrainId,Decision,DecidedByUserId,DecidedAt,GateSnapshotJson) VALUES('gn1','t1','Go','rte',?,'[]')", (NOW,))
check(dp, "DELETE FROM GoNoGoDecisions WHERE Id='gn1'", False, "delete a recorded decision", expect="immutable")
check(dp, "UPDATE MetricRollups SET WorkspaceId='w2' WHERE DeploymentId='d1'", False, "a rollup moved to another workspace", expect=WS)
# trg_Ws_AiCreditPacks_Update cannot be reached: trg_AiPack_Immutable refuses every update first (see parity_unproven.txt); this pins which rule answers
check(dp, "UPDATE AiCreditPacks SET WorkspaceId='w2' WHERE Id='cp1'", False, "a credit pack moved to another workspace is refused as an edit", expect="never changes once granted")
check(dp, "UPDATE ApprovalPolicyRequirements SET EligibleValue='tm2' WHERE Id='rq1'", False, "a policy seat re-pointed at another workspace's team", expect="team belongs to another workspace")
