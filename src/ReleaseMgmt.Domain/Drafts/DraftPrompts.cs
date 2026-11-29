namespace ReleaseMgmt.Domain.Drafts;

/// <summary>The prompt texts for the two drafts. Versioned: the version goes into the audit trail with every call, so bump it whenever a word here changes.</summary>
public static class DraftPrompts
{
    public const string ReleaseNotesVersion = "release-notes/1";
    public const string CommsVersion = "stakeholder-message/1";

    public static string Version(string kind) => kind == DraftKinds.Comms ? CommsVersion : ReleaseNotesVersion;

    private const string Rules =
        "You draft text for a person to review. You are given numbered source records, each with a key such as Gate:0193abc. Rules:\n" +
        "1. Write only what the records state. Never add a date, a number, a name, a cause, a promise or a status that is not in a record.\n" +
        "2. Write one claim per sentence. End every sentence with the key of each record it comes from, in square brackets, after the full stop: 'The payment gateway gate is certified. [Gate:0193abc]'. Use only the keys you were given, exactly as written.\n" +
        "3. If a sentence is worth writing but you are not sure the record supports it, still cite the record and add [REVIEW] after the citation. If no record supports it, leave the sentence out.\n" +
        "4. Do not write greetings, sign-offs, thanks, opinions, advice, or any sentence that says something was approved, sent, published or changed by you. You cannot do any of those; a person will.\n" +
        "5. Use only these headings, each on its own line after '## ': Summary, Highlights, Products, Gates, Deployment, Known issues, Open blockers, Needs review. Omit a heading with nothing under it.\n" +
        "6. Put each sentence on its own line starting with '- '. Plain text only: no links, images or HTML.\n" +
        "7. If the records are too thin to say anything, reply with one line under '## Needs review' that says which records are missing.";

    public static string System(string kind) => kind == DraftKinds.Comms
        ? "Task: draft the body of a stakeholder message about a release, for the audience named in the message template record. Keep the tone and order of that template where the records allow, but the template is only a guide to tone and structure: " +
          "do not copy any claim from it, and do not use {{tokens}}; state each fact yourself with its citation. Keep it short.\n" + Rules
        : "Task: draft release notes for the release described by the records: what it contains, which gates it has passed, how its deployment runs went, and what is still open (known issues, blockers).\n" + Rules;

    public static string Instruction(string kind) => kind == DraftKinds.Comms
        ? "Draft the stakeholder message now. Every sentence cites its records."
        : "Draft the release notes now. Every sentence cites its records.";
}
