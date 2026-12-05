using System.Text;
using System.Text.RegularExpressions;

namespace ReleaseMgmt.Domain.Drafts;

/// <summary>
/// REOS-188: reads a draft the way a reviewer would. The model is told to write one claim per sentence and to end each with the keys of the records it comes from, like <c>[Gate:0193...]</c>. This does not trust
/// it: a sentence with no citation, a citation of a key that was never given to the model, a figure that is not in the cited records, or a model's own <c>[REVIEW]</c> mark is flagged, and the person sees the flag
/// beside the sentence. A draft is never "clean" by assertion: only a sentence with a known citation and figures that appear in the cited text passes. Pure: no clock, no database.
/// </summary>
public static class DraftChecker
{
    private static readonly Regex Tag = new(@"\[(?<k>[A-Za-z]+:[^\]\s]+)\]", RegexOptions.Compiled);
    private static readonly Regex Review = new(@"\[\s*REVIEW\s*\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Number = new(@"\d+(?:[.,:/-]\d+)*", RegexOptions.Compiled);
    private static readonly Regex Bullet = new(@"^\s*(?:[-*•]|\d+[.)])\s+", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"[ \t]+", RegexOptions.Compiled);

    /// <summary>The only headings that are structure rather than claims. Any other heading is a sentence and needs a citation.</summary>
    public static readonly IReadOnlyList<string> Headings =
        ["Summary", "Highlights", "What is in this release", "Products", "Gates", "Deployment", "Known issues", "Open blockers", "Needs review",
         "Timeline", "Runs and rollbacks", "Failed and skipped steps", "Alerts", "Open actions"];   // REOS-192: the post-implementation review draft's headings

    public static CheckedDraft Check(string? text, IReadOnlyDictionary<string, string> facts)
    {
        var sentences = new List<DraftSentence>();
        foreach (var raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('#'))
            {
                var h = Spaces.Replace(line.TrimStart('#').Trim().TrimEnd(':'), " ");
                if (Headings.Contains(h, StringComparer.OrdinalIgnoreCase) && !Tag.IsMatch(h) && !Number.IsMatch(h)) { sentences.Add(new DraftSentence(sentences.Count, h, true, [], [])); continue; }
                line = line.TrimStart('#').Trim();   // any other heading is a claim like any sentence: it keeps its tags and needs a citation
            }
            foreach (var span in Split(Bullet.Replace(line, "")))
            {
                var s = Evaluate(span, sentences.Count, facts);
                if (s is not null) sentences.Add(s);
            }
        }
        return new CheckedDraft(sentences);
    }

    private static DraftSentence? Evaluate(string span, int index, IReadOnlyDictionary<string, string> facts)
    {
        var keys = Tag.Matches(span).Select(m => m.Groups["k"].Value).Distinct(StringComparer.Ordinal).ToList();
        var unsure = Review.IsMatch(span);
        var body = Spaces.Replace(Review.Replace(Tag.Replace(span, ""), ""), " ").Trim();
        body = Regex.Replace(body, @"\s+([.,;:!?])", "$1");
        if (body.Length == 0 || !body.Any(char.IsLetterOrDigit)) return null;

        var citations = keys.Select(k => new DraftCitation(k, facts.ContainsKey(k))).ToList();
        var flags = new List<DraftFlag>();
        if (citations.Count == 0) flags.Add(new(DraftFlagCodes.Uncited, "No source record is cited for this sentence"));
        foreach (var c in citations.Where(c => !c.Known)) flags.Add(new(DraftFlagCodes.UnknownSource, $"Cites {c.Key}, which is not one of the records this draft was given"));
        var known = citations.Where(c => c.Known).Select(c => facts[c.Key]).ToList();
        if (known.Count > 0)
        {
            var source = string.Join("\n", known);
            foreach (var n in Number.Matches(body).Select(m => m.Value.TrimEnd('.', ',', ':', '/', '-')).Distinct())
                if (n.Length > 0 && !source.Contains(n, StringComparison.OrdinalIgnoreCase)) flags.Add(new(DraftFlagCodes.FigureNotInSource, $"The figure {n} does not appear in the cited record"));
        }
        if (unsure) flags.Add(new(DraftFlagCodes.ModelUnsure, "The drafting model marked this sentence for review"));
        return new DraftSentence(index, body, false, citations, flags);
    }

    /// <summary>Splits a line into sentences. A sentence ends at . ! or ? followed by a space, a tag or the end (not inside brackets, and not at the dot of R26.12); tags that follow it belong to it.</summary>
    private static IEnumerable<string> Split(string line)
    {
        var sb = new StringBuilder();
        var depth = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            sb.Append(c);
            if (c == '[') depth++;
            else if (c == ']' && depth > 0) depth--;
            else if (depth == 0 && c is '.' or '!' or '?')
            {
                var next = i + 1 < line.Length ? line[i + 1] : ' ';
                if (next is '.' or '!' or '?') continue;
                if (!(char.IsWhiteSpace(next) || next == '[')) continue;
                // absorb the tags that follow the full stop
                var j = i + 1;
                while (true)
                {
                    var k = j; while (k < line.Length && char.IsWhiteSpace(line[k])) k++;
                    if (k < line.Length && line[k] == '[')
                    {
                        var end = line.IndexOf(']', k);
                        if (end < 0) break;
                        sb.Append(line, j, end - j + 1); j = end + 1;
                    }
                    else break;
                }
                i = j - 1;
                yield return sb.ToString(); sb.Clear();
            }
        }
        if (sb.ToString().Trim().Length > 0) yield return sb.ToString();
    }

    /// <summary>The text with every citation and review mark taken out, for use as a message once a person has approved it. Headings stay as plain lines.</summary>
    public static string Clean(string? text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Split('\n').Select(l =>
        {
            var t = Review.Replace(Tag.Replace(l, ""), "");
            t = Spaces.Replace(t, " ");
            t = Regex.Replace(t, @"\s+([.,;:!?])", "$1").TrimEnd();
            return t.TrimStart().StartsWith('#') ? t.TrimStart().TrimStart('#').Trim() : t;
        });
        return string.Join("\n", lines).Trim();
    }
}
