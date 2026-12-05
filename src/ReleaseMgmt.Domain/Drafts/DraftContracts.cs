using ReleaseMgmt.Domain.Ai;

namespace ReleaseMgmt.Domain.Drafts;

/// <summary>
/// REOS-188 (D58, D12): drafted release notes and stakeholder messages. The AI only drafts; a person reviews, edits and approves (the decision is recorded through the existing AI audit trail),
/// every sentence cites the source row it comes from, and nothing here changes a status or sends a message. The drafts feature adds no table: a draft is an AiActions row, its sources are the
/// labelled inputs of that call, and the checks below are pure functions of the draft text and the facts.
/// </summary>
public static class DraftKinds
{
    public const string ReleaseNotes = "release-notes";
    public const string Comms = "comms";
    /// <summary>REOS-192: a draft of a post-implementation review's summary. It is not in <see cref="All"/> or <see cref="IsKnown"/>: the release drafts routes never create or show one; the <c>/ai/pir</c> routes do (audit-read roles only, because its facts include the release's audit timeline).</summary>
    public const string Pir = "pir";
    public static readonly IReadOnlyList<string> All = [ReleaseNotes, Comms];

    public static bool IsKnown(string? kind) => kind is ReleaseNotes or Comms;
    public static string Feature(string kind) => kind == Comms ? AiFeatures.CommsDraft : kind == Pir ? AiFeatures.PirDraft : AiFeatures.ReleaseNotes;
    public static string? KindOf(string feature) => feature == AiFeatures.CommsDraft ? Comms : feature == AiFeatures.ReleaseNotes ? ReleaseNotes : feature == AiFeatures.PirDraft ? Pir : null;
}

/// <summary>One source record the draft may cite. <c>Key</c> is <c>Kind:id</c> (for example <c>Gate:0193...</c>): the kind names the table, the id is the row. <c>Text</c> is what the model was shown.</summary>
public sealed record DraftFact(string Key, string Text)
{
    public string Kind => Key[..Key.IndexOf(':')];
    public string RowId => Key[(Key.IndexOf(':') + 1)..];
}

/// <summary>The facts of one release at one moment. <c>Digest</c> identifies exactly which facts a draft was written from, so a draft can say whether the release data has moved since.</summary>
public sealed record FactSheet(string TrainId, string TrainTitle, int TrainVersion, IReadOnlyList<DraftFact> Facts, string Digest, bool ManifestConnected)
{
    public const string SnapshotPrefix = "Snapshot:";
    public static string DigestOf(IEnumerable<DraftFact> facts) => AiHash.Sha256(string.Join('\n', facts.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + "\t" + f.Text)))[..16];
}

/// <summary>
/// The GitHub manifest, when a GitHub connection exists (the story's optional input). Returns facts keyed <c>Manifest:id</c> (a merged change, a tag, a build): the title and number only, never ticket text.
/// No implementation ships yet (there is no GitHub connector in the app); with none registered the draft says the manifest was not available and cites only what the app itself holds.
/// </summary>
public interface IReleaseManifestSource
{
    Task<IReadOnlyList<DraftFact>> ReadAsync(string workspaceId, string trainId, CancellationToken ct = default);
}

public sealed record DraftCitation(string Key, bool Known);
public sealed record DraftFlag(string Code, string Message);

/// <summary>One sentence of a draft with the sources it cites and why, if at all, it needs a person's attention. A heading is structure, not a claim.</summary>
public sealed record DraftSentence(int Index, string Text, bool Heading, IReadOnlyList<DraftCitation> Citations, IReadOnlyList<DraftFlag> Flags)
{
    public bool Flagged => Flags.Count > 0;
}

public sealed record CheckedDraft(IReadOnlyList<DraftSentence> Sentences)
{
    public int Claims => Sentences.Count(s => !s.Heading);
    public int FlaggedCount => Sentences.Count(s => s.Flagged);
    public int UncitedCount => Sentences.Count(s => s.Flags.Any(f => f.Code == DraftFlagCodes.Uncited));
    public IReadOnlyDictionary<string, int> FlagTotals => Sentences.SelectMany(s => s.Flags).GroupBy(f => f.Code).ToDictionary(g => g.Key, g => g.Count());
}

public static class DraftFlagCodes
{
    public const string Uncited = "Uncited";
    public const string UnknownSource = "UnknownSource";
    public const string FigureNotInSource = "FigureNotInSource";
    public const string ModelUnsure = "ModelUnsure";
}

public static class DraftGuards
{
    public const string DraftKind = "DraftKind";
    public const string DraftTrain = "DraftTrain";
    public const string DraftTemplate = "DraftTemplate";
    public const string DraftNotADraft = "DraftNotADraft";
    public const string DraftFlagsOpen = "DraftFlagsOpen";
    public const string DraftStale = "DraftStale";
    public const string DraftRefused = "DraftRefused";
    public const string PirDraftNoPir = "PirDraftNoPir";
    public const string PirDraftClosed = "PirDraftClosed";
}
