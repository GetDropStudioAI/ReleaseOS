namespace ReleaseMgmt.Domain.Drafts;

/// <summary>The prompt texts for the two drafts. Versioned: the version goes into the audit trail with every call, so bump it whenever a word here changes.</summary>
public static class DraftPrompts
{
    public const string ReleaseNotesVersion = "release-notes/1";
    public const string CommsVersion = "stakeholder-message/1";
    public const string PirVersion = "pir-draft/1";

    public static string Version(string kind) => kind == DraftKinds.Comms ? CommsVersion : kind == DraftKinds.Pir ? PirVersion : ReleaseNotesVersion;

    private const string NotesHeadings = "Summary, Highlights, Products, Gates, Deployment, Known issues, Open blockers, Needs review";
    private const string PirHeadings = "Summary, Timeline, Runs and rollbacks, Failed and skipped steps, Alerts, Open actions, Needs review";

    private static string Rules(string headings) =>
        "You draft text for a person to review. You are given numbered source records, each with a key such as Gate:0193abc. Rules:\n" +
        "1. Write only what the records state. Never add a date, a number, a name, a cause, a promise or a status that is not in a record.\n" +
        "2. Write one claim per sentence. End every sentence with the key of each record it comes from, in square brackets, after the full stop: 'The payment gateway gate is certified. [Gate:0193abc]'. Use only the keys you were given, exactly as written.\n" +
        "3. If a sentence is worth writing but you are not sure the record supports it, still cite the record and add [REVIEW] after the citation. If no record supports it, leave the sentence out.\n" +
        "4. Do not write greetings, sign-offs, thanks, opinions, advice, or any sentence that says something was approved, sent, published or changed by you. You cannot do any of those; a person will.\n" +
        $"5. Use only these headings, each on its own line after '## ': {headings}. Omit a heading with nothing under it.\n" +
        "6. Put each sentence on its own line starting with '- '. Plain text only: no links, images or HTML.\n" +
        "7. If the records are too thin to say anything, reply with one line under '## Needs review' that says which records are missing.";

    /// <summary>The extra rules of the review draft (REOS-192): it describes what the records show happened and leaves the cause and the lessons to the people who held the review.</summary>
    private const string PirRules =
        "8. This is a draft summary for a post-implementation review. Say what happened, in time order, from the timeline, run, step, rollback and alert records. Do not state a root cause, a lesson, a fault or a person's blame: " +
        "no record says them. If a cause is worth asking about, write it as a question under '## Needs review' and cite the records it asks about. Times are UTC as the records give them.\n";

    public static string System(string kind) => kind == DraftKinds.Comms
        ? "Task: draft the body of a stakeholder message about a release, for the audience named in the message template record. Keep the tone and order of that template where the records allow, but the template is only a guide to tone and structure: " +
          "do not copy any claim from it, and do not use {{tokens}}; state each fact yourself with its citation. Keep it short.\n" + Rules(NotesHeadings)
        : kind == DraftKinds.Pir
        ? "Task: draft the summary of the post-implementation review of the release described by the records: what happened to it between its gates and its deployment runs, which steps failed or were skipped, whether a rollback happened, and which alerts were raised.\n" + Rules(PirHeadings) + PirRules
        : "Task: draft release notes for the release described by the records: what it contains, which gates it has passed, how its deployment runs went, and what is still open (known issues, blockers).\n" + Rules(NotesHeadings);

    public static string Instruction(string kind) => kind == DraftKinds.Comms
        ? "Draft the stakeholder message now. Every sentence cites its records."
        : kind == DraftKinds.Pir
        ? "Draft the review summary now. Every sentence cites its records; put open questions under Needs review."
        : "Draft the release notes now. Every sentence cites its records.";
}
