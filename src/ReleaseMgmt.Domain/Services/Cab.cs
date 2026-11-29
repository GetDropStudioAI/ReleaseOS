namespace ReleaseMgmt.Domain.Services;

/// <summary>
/// REOS-175 and REOS-177 (D56, D63): the CAB module's vocabulary and its pure rules. The services call these first so a person gets a readable 422; the triggers in
/// <c>db/schema.sql</c> (block "REOS-175 + REOS-177") repeat the same rules as the backstop, and use the same message text.
/// </summary>
public static class ChangeTypes
{
    public const string Standard = "Standard", Normal = "Normal", Emergency = "Emergency";
    public static readonly string[] All = [Standard, Normal, Emergency];
}

public static class ChangeStatuses
{
    public const string Draft = "Draft", Submitted = "Submitted", Approved = "Approved", Rejected = "Rejected", Implemented = "Implemented", Closed = "Closed", Cancelled = "Cancelled";
    public static readonly string[] All = [Draft, Submitted, Approved, Rejected, Implemented, Closed, Cancelled];
}

public static class ChangeRiskLevels
{
    public const string Low = "Low", Medium = "Medium", High = "High", Critical = "Critical";
    public static readonly string[] All = [Low, Medium, High, Critical];
}

public static class CabMeetingStatuses
{
    public const string Planned = "Planned", InProgress = "InProgress", Completed = "Completed", Cancelled = "Cancelled";
}

public static class CabDecisionKinds
{
    public const string Approved = "Approved", Rejected = "Rejected", Deferred = "Deferred";
    public static readonly string[] All = [Approved, Rejected, Deferred];
    /// <summary>A verdict moves a change; Deferred only records that the CAB looked and wants more.</summary>
    public static bool IsVerdict(string decision) => decision is Approved or Rejected;
}

public static class CabAttendeeRoles
{
    public const string Member = "Member", Guest = "Guest";
    public static readonly string[] All = [Member, Guest];
}

public static class CabAttendance
{
    public const string Invited = "Invited", Attended = "Attended", Absent = "Absent";
    public static readonly string[] All = [Invited, Attended, Absent];
}

/// <summary>Service guard names of the CAB module (422 <c>{guard, message}</c>).</summary>
public static class CabGuards
{
    public const string ChangeInvalid = "ChangeInvalid";
    public const string IllegalChangeTransition = "IllegalChangeTransition";
    public const string ChangeNotEditable = "ChangeNotEditable";
    public const string ChangeNeedsRollbackNote = "ChangeNeedsRollbackNote";
    public const string ChangeNeedsWindow = "ChangeNeedsWindow";
    public const string ChangeNotAwaitingDecision = "ChangeNotAwaitingDecision";
    public const string OnlyEmergencyBeforeApproval = "OnlyEmergencyBeforeApproval";
    /// <summary>REOS-177 rule 1: a requester cannot approve or reject their own change.</summary>
    public const string ChangeSelfApproval = "ChangeSelfApproval";
    /// <summary>REOS-177 rule 2: the CAB chair cannot be the only approver of a change they raised.</summary>
    public const string ChangeChairSoleApprover = "ChangeChairSoleApprover";
    /// <summary>REOS-177 rule 3: an Emergency change needs a second person's review before it is closed.</summary>
    public const string ChangeEmergencyNeedsReview = "ChangeEmergencyNeedsReview";
    public const string CabMeetingInvalid = "CabMeetingInvalid";
    public const string IllegalMeetingTransition = "IllegalMeetingTransition";
    public const string CabMeetingClosed = "CabMeetingClosed";
    public const string CabChangeNotSubmitted = "CabChangeNotSubmitted";
    public const string CabDuplicate = "CabDuplicate";
    public const string CabNotMember = "CabNotMember";
    /// <summary>REOS-178: someone who is not on the roll answered an invitation they do not have.</summary>
    public const string CabNotInvited = "CabNotInvited";
    /// <summary>REOS-178: the answer is not Accepted, Declined or Tentative.</summary>
    public const string CabResponseInvalid = "CabResponseInvalid";
}

/// <summary>The exact texts of the three separation-of-duties rules. The trigger raises the same words (a test compares them).</summary>
public static class CabRuleText
{
    public const string SelfApproval = "Separation of duties: you cannot approve or reject a change you requested";
    public const string ChairSoleApprover = "Separation of duties: the CAB chair cannot be the only approver of a change they raised; a second approver is needed";
    public const string EmergencyNeedsReview = "Separation of duties: an Emergency change needs a review by a second person before it can be closed";
}

public static class CabRules
{
    /// <summary>Draft &gt; Submitted &gt; Approved | Rejected | Cancelled; Approved &gt; Implemented | Cancelled; Implemented &gt; Closed; Draft &gt; Cancelled; Submitted &gt; Implemented (Emergency only, checked apart). Rejected, Closed and Cancelled are final.</summary>
    public static bool IsLegalChangeMove(string from, string to) => (from, to) switch
    {
        (ChangeStatuses.Draft, ChangeStatuses.Submitted or ChangeStatuses.Cancelled) => true,
        (ChangeStatuses.Submitted, ChangeStatuses.Approved or ChangeStatuses.Rejected or ChangeStatuses.Cancelled or ChangeStatuses.Implemented) => true,
        (ChangeStatuses.Approved, ChangeStatuses.Implemented or ChangeStatuses.Cancelled) => true,
        (ChangeStatuses.Implemented, ChangeStatuses.Closed) => true,
        _ => false,
    };

    public static bool IsLegalMeetingMove(string from, string to) => (from, to) switch
    {
        (CabMeetingStatuses.Planned, CabMeetingStatuses.InProgress or CabMeetingStatuses.Cancelled) => true,
        (CabMeetingStatuses.InProgress, CabMeetingStatuses.Completed or CabMeetingStatuses.Cancelled) => true,
        _ => false,
    };

    /// <summary>Rule 1: the person who requested a change cannot approve or reject it (deferring is not a verdict).</summary>
    public static bool IsSelfApproval(string requestedBy, string decidedBy, string decision) => CabDecisionKinds.IsVerdict(decision) && requestedBy == decidedBy;

    /// <summary>
    /// Rule 2: <paramref name="approver"/> chairs the meeting that has the change on its agenda (or recorded the decision) and raised the change (requested it, or keyed it in), and no one
    /// else who did not raise it has approved. <paramref name="otherApprovers"/> are the people with an Approved decision on the change, not counting <paramref name="approver"/>.
    /// </summary>
    public static bool ChairIsSoleApprover(string approver, bool approverChairs, string requestedBy, string createdBy, IEnumerable<string> otherApprovers) =>
        approverChairs && (approver == requestedBy || approver == createdBy) && !otherApprovers.Any(p => p != requestedBy && p != createdBy);
}

/// <summary>REOS-178: the repeat patterns a CAB meeting series can use. A small fixed set on purpose (D56, no custom recurrence builder): every week, every second week, every fourth week.</summary>
public static class CabRepeatPatterns
{
    public const string None = "None", Weekly = "Weekly", Every2Weeks = "Every2Weeks", Every4Weeks = "Every4Weeks";
    public static readonly string[] All = [Weekly, Every2Weeks, Every4Weeks];
    /// <summary>How many meetings a series makes. Fixed too: a quarter, two, three, six months of weeklies.</summary>
    public static readonly int[] Counts = [4, 8, 12, 26];
    public const int DefaultCount = 12;

    public static int StepDays(string pattern) => pattern switch { Weekly => 7, Every2Weeks => 14, Every4Weeks => 28, _ => throw new ArgumentOutOfRangeException(nameof(pattern), pattern, "Not a CAB repeat pattern") };

    public static string Label(string pattern) => pattern switch { Weekly => "Every week", Every2Weeks => "Every 2 weeks", Every4Weeks => "Every 4 weeks", _ => "Does not repeat" };
}

/// <summary>REOS-178: an attendee's answer to an invitation. <c>NoResponse</c> is the state before they answer; it is never something a person sends.</summary>
public static class CabResponses
{
    public const string NoResponse = "NoResponse", Accepted = "Accepted", Declined = "Declined", Tentative = "Tentative";
    public static readonly string[] Answers = [Accepted, Declined, Tentative];
}

/// <summary>One meeting a schedule would make: its place in the series, its time, and where a holiday or weekend moved it from.</summary>
public sealed record CabSlot(int Index, DateTime StartsAt, DateTime EndsAt, DateOnly? MovedFrom = null, string? MovedBecause = null);

/// <summary>
/// REOS-178: where a CAB series lands. The nth meeting is the first plus n steps of the pattern; a step that falls on a weekend or a workspace holiday moves to the next business day (same time of day, UTC), and later
/// meetings still count from the first, so one holiday moves one meeting and not the rest. Days are UTC days, as everywhere in the app (D44). The "proposals" endpoint and the creation of a series both call this, so what is
/// proposed is exactly what is made.
/// </summary>
public static class CabSchedule
{
    public static IReadOnlyList<CabSlot> Plan(DateTime firstStartsAt, int durationMinutes, string pattern, int count, IReadOnlyDictionary<DateOnly, string> holidays)
    {
        var step = pattern == CabRepeatPatterns.None ? 0 : CabRepeatPatterns.StepDays(pattern);
        var n = pattern == CabRepeatPatterns.None ? 1 : count;
        var off = holidays.Keys.ToHashSet();
        var first = DateTime.SpecifyKind(firstStartsAt, DateTimeKind.Utc);
        var slots = new List<CabSlot>(n);
        for (var i = 0; i < n; i++)
        {
            var start = first.AddDays(step * i);
            var day = DateOnly.FromDateTime(start);
            DateOnly? from = null; string? why = null;
            if (!BusinessDays.IsBusinessDay(day, off))
            {
                why = holidays.TryGetValue(day, out var name) ? name : day.DayOfWeek.ToString();
                from = day;
                var d = day;
                while (!BusinessDays.IsBusinessDay(d, off)) d = d.AddDays(1);
                start = start.AddDays(d.DayNumber - day.DayNumber);
            }
            slots.Add(new CabSlot(i + 1, start, start.AddMinutes(durationMinutes), from, why));
        }
        return slots;
    }
}

/// <summary>REOS-178: the stable identity of a CAB meeting in a calendar. Derived from the meeting's id and never from a date, so moving the meeting updates the same event (the same rule as every other ICS event, REOS-51).</summary>
public static class CabCalendarIds
{
    public static string Uid(string meetingId) => $"{meetingId}-cab@releasemgmt";
}
