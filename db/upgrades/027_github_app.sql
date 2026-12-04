-- Upgrade 027 (REOS-170; D61): the GitHub App (read-only): installations, linked repositories, merged pull requests, tags and release manifests.
-- From: migrations 20261203021339_Schema + 20261203021350_Triggers (after 023).
-- To:   migrations 20261203232609_Schema + 20261203232620_Triggers.
-- Run with the app stopped and after a backup (docs/RUNBOOK_OPERATIONS.md section 8):  sqlite3 releaseos.db < db/upgrades/027_github_app.sql
-- One transaction. Text below is verbatim from db/schema.sql (the three blocks delimited ">>> UPGRADE 027"):
--  * New tables: GitHubInstallations, GitHubRepositories, GitHubPullRequests, GitHubTags, GitHubManifests and GitHubManifestItems. They start EMPTY: there is no installation until an administrator registers one, so nothing is read from GitHub after the upgrade.
--    No credential is stored in them: the App's private key lives in a Data Protection file under the credentials directory (CLAUDE.md rule 11); installation tokens are held in memory only.
--  * New triggers: 18 (workspace boundary, an installation never holds a write or admin permission, a merged pull request's identity is fixed, a manifest and its items are a snapshot that is never changed or deleted). New indexes: 4.
--    No existing table changes, so nothing is rebuilt and no existing trigger is dropped. The Webhook and SyncEngine sources of SyncAlerts and the GitHub source of inbound webhooks already exist.
--
-- Written against the state after 023 (origin/main when this was written; upgrades 024 and 025 are not merged yet, and 026 is built in parallel). The three places marked CHAIN 1-3 carry the previous pair as the guard and the regenerated pair as the result:
-- the coordinator re-chains this script after whichever merges first, and renumbers it if it must.

PRAGMA foreign_keys=OFF;
BEGIN IMMEDIATE;

-- Refuses to run twice or against the wrong database: the INSERT fails on the CHECK unless exactly the previous upgrade's migrations are recorded.
CREATE TEMP TABLE _upgrade_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _upgrade_guard SELECT (SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId))
    = '20261203021339_Schema,20261203021350_Triggers';   -- CHAIN 1
DROP TABLE _upgrade_guard;

-- >>> UPGRADE 027 (REOS-170, D61): GitHub App (read-only). TABLES. Delimited so a merge with another session's block is a paste. >>>
-- ReleaseOS reads pull requests, tags and releases from GitHub to build a release manifest. The GitHub App asks for READ permissions only: GrantedPermissions is what GitHub reports for an installation, and a database rule refuses one with write or admin in it.
-- No credential is stored here: the App's private key lives in a Data Protection file under the credentials directory (CLAUDE.md rule 11), installation tokens live in memory for under an hour, and the webhook secret is the inbound endpoint's own (UPGRADE 021).
-- Keys, titles, authors and dates only (OI-12): a pull request's description, comments, diff and reviewers are never read or kept.
CREATE TABLE GitHubInstallations (                        -- one row per installation of the App on a GitHub account or organisation, per workspace; Removed is history (the row stays: manifests were built from it)
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    InstallationId INTEGER NOT NULL CHECK (InstallationId > 0),   -- GitHub's id of the installation: where installation tokens are requested
    AppId INTEGER NOT NULL CHECK (AppId > 0),
    AccountLogin TEXT NOT NULL CHECK (length(AccountLogin) BETWEEN 1 AND 100 AND AccountLogin NOT GLOB '*[^A-Za-z0-9-]*'),
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Suspended','Removed')),
    GrantedPermissions TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(GrantedPermissions) AND json_type(GrantedPermissions) = 'object' AND length(GrantedPermissions) <= 2000),   -- {"pull_requests":"read","contents":"read","metadata":"read"}
    LastSyncedAt TEXT,
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (WorkspaceId, InstallationId)
);

CREATE TABLE GitHubRepositories (                         -- a repository the workspace linked: only linked repositories are read, and only they accept webhook events
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    InstallationRowId TEXT NOT NULL REFERENCES GitHubInstallations(Id),
    FullName TEXT NOT NULL CHECK (FullName = lower(FullName) AND length(FullName) BETWEEN 3 AND 140 AND FullName GLOB '?*/?*' AND FullName NOT GLOB '*/*/*' AND FullName NOT GLOB '*[^a-z0-9._/-]*'),   -- owner/name, lower case (GitHub does not tell them apart)
    Status TEXT NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active','Unlinked')),
    LastSyncedAt TEXT,
    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
    CreatedAt TEXT NOT NULL,
    LastChangedByUserId TEXT REFERENCES Users(Id),
    LastChangedAt TEXT,
    Version INTEGER NOT NULL DEFAULT 1,
    UNIQUE (WorkspaceId, FullName)
);

CREATE TABLE GitHubPullRequests (                         -- merged pull requests only (the manifest lists merges); keyed by repository and number, so a replayed webhook or a second sync changes nothing
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    RepositoryId TEXT NOT NULL REFERENCES GitHubRepositories(Id),
    Number INTEGER NOT NULL CHECK (Number > 0),
    Title TEXT NOT NULL CHECK (length(Title) BETWEEN 1 AND 300),
    AuthorLogin TEXT CHECK (AuthorLogin IS NULL OR length(AuthorLogin) BETWEEN 1 AND 100),
    BaseRef TEXT CHECK (BaseRef IS NULL OR length(BaseRef) BETWEEN 1 AND 255),
    MergedAt TEXT NOT NULL,
    MergeCommitSha TEXT NOT NULL CHECK (length(MergeCommitSha) IN (40,64) AND MergeCommitSha NOT GLOB '*[^0-9a-f]*'),
    Source TEXT NOT NULL CHECK (Source IN ('Webhook','Sync')),   -- how ReleaseOS first learned of it
    FirstSeenAt TEXT NOT NULL,
    LastSeenAt TEXT NOT NULL,
    UNIQUE (RepositoryId, Number)
);

CREATE TABLE GitHubTags (                                 -- a tag of a linked repository (from a push of a tag, a sync, or a release event); ReleaseName and ReleasePublishedAt are set when GitHub has a published release for it
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    RepositoryId TEXT NOT NULL REFERENCES GitHubRepositories(Id),
    Name TEXT NOT NULL CHECK (length(Name) BETWEEN 1 AND 255 AND Name NOT GLOB '*[^A-Za-z0-9._/+-]*'),
    CommitSha TEXT NOT NULL CHECK (length(CommitSha) IN (40,64) AND CommitSha NOT GLOB '*[^0-9a-f]*'),
    CommitAt TEXT,
    ReleaseName TEXT CHECK (ReleaseName IS NULL OR length(ReleaseName) <= 200),
    ReleasePublishedAt TEXT,
    IsPrerelease INTEGER NOT NULL DEFAULT 0 CHECK (IsPrerelease IN (0,1)),
    FirstSeenAt TEXT NOT NULL,
    LastSeenAt TEXT NOT NULL,
    UNIQUE (RepositoryId, Name)
);

CREATE TABLE GitHubManifests (                            -- the merged pull requests between two tags, linked to a release, as they were when built: a snapshot, never changed. A rebuild is a new row; the newest per (release, repository) is the one in the evidence pack
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    ReleaseTrainId TEXT NOT NULL REFERENCES ReleaseTrains(Id),
    RepositoryId TEXT NOT NULL REFERENCES GitHubRepositories(Id),
    FromTag TEXT NOT NULL CHECK (length(FromTag) BETWEEN 1 AND 255),
    ToTag TEXT NOT NULL CHECK (length(ToTag) BETWEEN 1 AND 255),
    FromSha TEXT NOT NULL CHECK (length(FromSha) IN (40,64) AND FromSha NOT GLOB '*[^0-9a-f]*'),
    ToSha TEXT NOT NULL CHECK (length(ToSha) IN (40,64) AND ToSha NOT GLOB '*[^0-9a-f]*'),
    CommitCount INTEGER NOT NULL CHECK (CommitCount >= 0),
    PullRequestCount INTEGER NOT NULL CHECK (PullRequestCount >= 0),
    BuiltByUserId TEXT NOT NULL REFERENCES Users(Id),
    BuiltAt TEXT NOT NULL,
    CHECK (FromTag <> ToTag)
);

CREATE TABLE GitHubManifestItems (                        -- one merged pull request in a manifest
    Id TEXT PRIMARY KEY,
    ManifestId TEXT NOT NULL REFERENCES GitHubManifests(Id),
    WorkspaceId TEXT NOT NULL DEFAULT 'default' REFERENCES Workspaces(Id),
    Number INTEGER NOT NULL CHECK (Number > 0),
    Title TEXT NOT NULL CHECK (length(Title) BETWEEN 1 AND 300),
    AuthorLogin TEXT CHECK (AuthorLogin IS NULL OR length(AuthorLogin) BETWEEN 1 AND 100),
    MergedAt TEXT NOT NULL,
    MergeCommitSha TEXT NOT NULL CHECK (length(MergeCommitSha) IN (40,64) AND MergeCommitSha NOT GLOB '*[^0-9a-f]*'),
    UNIQUE (ManifestId, Number)
);
-- <<< UPGRADE 027 TABLES <<<

-- >>> UPGRADE 027 (REOS-170, D61): GitHub App. TRIGGERS, in file order (SQLite fires same-event triggers newest-first, so the rule written last is the one reported first). >>>
--   1-6  Nothing moves workspace    7-11  A child belongs to its parent's workspace (a manifest to its release's and its repository's)    12  A pull request's identity never changes
--   13-14  An installation never holds a write or admin permission (the App is read-only)    15-18  A manifest and its items are a snapshot: never changed, never deleted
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
-- <<< UPGRADE 027 TRIGGERS <<<

-- >>> UPGRADE 027 (REOS-170, D61): GitHub App. INDEXES. >>>
CREATE INDEX IX_GitHubInstallations_Workspace ON GitHubInstallations(WorkspaceId, Status);
CREATE INDEX IX_GitHubRepositories_Installation ON GitHubRepositories(InstallationRowId);
CREATE INDEX IX_GitHubPullRequests_Merged ON GitHubPullRequests(RepositoryId, MergedAt);
CREATE INDEX IX_GitHubManifests_Release ON GitHubManifests(ReleaseTrainId, RepositoryId, BuiltAt);
-- <<< UPGRADE 027 INDEXES <<<

-- The app's startup migration must see the new migrations as applied.
DELETE FROM __EFMigrationsHistory WHERE MigrationId IN ('20261203021339_Schema', '20261203021350_Triggers');   -- CHAIN 2
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES   -- CHAIN 3
    ('20261203232609_Schema', '10.0.12'),
    ('20261203232620_Triggers', '10.0.12');

COMMIT;
PRAGMA foreign_keys=ON;
PRAGMA foreign_key_check;
PRAGMA integrity_check;
