using Tenantry.Core.Directory;
using Tenantry.Core.Lists;

namespace Tenantry.ViewModels.Lists;

/// <summary>Mail &amp; security's lists (5a): quarantined mail and message trace results.</summary>
public static class MailSecurityLists
{
    // ---- Quarantine -------------------------------------------------------------------------

    public static class Q
    {
        public const string Received = "received";
        public const string Sender = "sender";
        public const string Recipients = "recipients";
        public const string Subject = "subject";
        public const string Reason = "reason";
        public const string Policy = "policy";
        public const string Status = "status";
        public const string Expires = "expires";
        public const string Size = "size";

        public const string Held = "Held";
        public const string Released = "Released";
        public const string Requested = "Release Requested";
        public const string Denied = "Release Denied";
    }

    public static string StatusOf(QuarantinedMessage m) => m.ReleaseStatus.ToUpperInvariant() switch
    {
        "RELEASED" => Q.Released,
        "REQUESTED" => Q.Requested,
        "DENIED" => Q.Denied,
        _ => Q.Held,
    };

    static readonly string[] Reasons = ["Phishing", "High-Confidence Phishing", "Malware", "Spam", "High-Confidence Spam", "Bulk Mail", "Mail Flow Rule"];

    public static IReadOnlyList<Field<QuarantinedMessage>> QuarantineFields { get; } =
    [
        new() { Key = Q.Received, Label = "Received", Kind = FieldKind.Date, Aliases = ["date", "when"], Date = m => m.Received },
        new() { Key = Q.Sender, Label = "Sender", Kind = FieldKind.Text, Searchable = true, Aliases = ["from"], Text = m => m.Sender },
        new() { Key = Q.Recipients, Label = "Recipients", Kind = FieldKind.Text, Searchable = true, Aliases = ["to", "recipient"], Text = m => string.Join(", ", m.Recipients) },
        new() { Key = Q.Subject, Label = "Subject", Kind = FieldKind.Text, Searchable = true, Text = m => m.Subject },
        new() { Key = Q.Reason, Label = "Reason", Kind = FieldKind.Choice, Aliases = ["type"], ChoiceOrder = Reasons, Text = m => m.ReasonText },
        new() { Key = Q.Policy, Label = "Policy", Kind = FieldKind.Choice, EmptyLabel = "None", Text = m => m.Policy },
        new() { Key = Q.Status, Label = "Status", Kind = FieldKind.Choice, ChoiceOrder = [Q.Held, Q.Requested, Q.Released, Q.Denied], Text = StatusOf },
        new() { Key = Q.Expires, Label = "Expires", Kind = FieldKind.Date, Date = m => m.Expires },
        new() { Key = Q.Size, Label = "Size (KB)", Kind = FieldKind.Number, Number = m => m.Size is { } s ? Math.Round(s / 1024.0) : null },
    ];

    static readonly ListQuery Newest = ListQuery.Empty with { Sort = [new SortLevel(Q.Received, Descending: true)] };

    static SavedView View(string id, string name, bool pinned, params Condition[] where) =>
        new(id, name, Newest with { Where = ConditionGroup.All(where) }, BuiltIn: true, Pinned: pinned);

    public static IReadOnlyList<SavedView> QuarantineViews { get; } =
    [
        View("held", "Held", true, new ChoiceCondition(Q.Status, [Q.Held], [])),
        View("requested", "Release Requested", true, new ChoiceCondition(Q.Status, [Q.Requested], [])),
        View("phish", "Phishing", true, new ChoiceCondition(Q.Reason, ["Phishing", "High-Confidence Phishing"], [])),
        View("malware", "Malware", true, new ChoiceCondition(Q.Reason, ["Malware", "Malware in SharePoint or OneDrive"], [])),
        View("spam", "Spam and Bulk", true, new ChoiceCondition(Q.Reason, ["Spam", "High-Confidence Spam", "Bulk Mail"], [])),
        View("released", "Released", false, new ChoiceCondition(Q.Status, [Q.Released], [])),
        View("all", "All", false),
    ];

    static (string, BadgeKind) ReasonBadge(QuarantinedMessage m) => m.Reason switch
    {
        "Malware" or "SPOMalware" or "HighConfPhish" => (m.ReasonText, BadgeKind.Danger),
        "Phish" => (m.ReasonText, BadgeKind.Warning),
        _ => (m.ReasonText, BadgeKind.Neutral),
    };

    static (string, BadgeKind) StatusBadge(QuarantinedMessage m) => StatusOf(m) switch
    {
        Q.Released => (Q.Released, BadgeKind.Success),
        Q.Requested => (Q.Requested, BadgeKind.Info),
        Q.Denied => (Q.Denied, BadgeKind.Neutral),
        _ => (Q.Held, BadgeKind.Neutral),
    };

    public static ListDefinition<QuarantinedMessage> Quarantine(Func<QuarantinedMessage, object> preview) => new()
    {
        Key = "quarantine",
        Title = "Quarantine",
        Noun = "messages",
        Fields = QuarantineFields,
        Id = m => m.Identity,
        Views = QuarantineViews,
        SearchHint = "Search senders, recipients, subjects… or try reason:phishing status:held",
        Preview = preview,
        Columns =
        [
            new() { Key = Q.Subject, Header = "Message", Cell = CellKind.Primary, MinWidth = 280, DefaultWidth = 380,
                Text = m => m.Subject, Subtitle = m => $"From {m.Sender}", SubtitleHeader = "Sender", SubtitleExport = m => m.Sender, Initials = m => Display.Initials(m.Sender) },
            new() { Key = Q.Recipients, Header = "To", Cell = CellKind.Text, MinWidth = 180, DefaultWidth = 240, Text = m => string.Join(", ", m.Recipients) },
            new() { Key = Q.Reason, Header = "Reason", Cell = CellKind.Badge, MinWidth = 150, DefaultWidth = 190, Badge = ReasonBadge },
            new() { Key = Q.Status, Header = "Status", Cell = CellKind.Badge, MinWidth = 130, DefaultWidth = 150, Badge = StatusBadge },
            new() { Key = Q.Received, Header = "Received", Cell = CellKind.Date, MinWidth = 130, DefaultWidth = 150, Date = m => m.Received },
            new() { Key = Q.Expires, Header = "Expires", Cell = CellKind.Date, MinWidth = 120, DefaultWidth = 140, DefaultVisible = false, Date = m => m.Expires },
            new() { Key = Q.Policy, Header = "Policy", Cell = CellKind.Text, MinWidth = 140, DefaultWidth = 180, DefaultVisible = false, Text = m => m.Policy },
            new() { Key = Q.Size, Header = "Size (KB)", Cell = CellKind.Number, MinWidth = 90, DefaultWidth = 100, DefaultVisible = false,
                Number = m => m.Size is { } s ? Math.Round(s / 1024.0) : null },
        ],
    };

    // ---- Mail flow rules --------------------------------------------------------------------

    public static class R
    {
        public const string Order = "order";
        public const string Name = "name";
        public const string State = "state";
        public const string Mode = "mode";
        public const string Does = "does";
        public const string When = "when";
        public const string Changed = "changed";
        public const string ChangedBy = "changedby";

        public const string On = "On";
        public const string Off = "Off";
    }

    public static IReadOnlyList<Field<MailFlowRule>> RuleFields { get; } =
    [
        new() { Key = R.Order, Label = "Order", Kind = FieldKind.Number, Aliases = ["priority"], Number = r => r.Priority + 1 },
        new() { Key = R.Name, Label = "Name", Kind = FieldKind.Text, Searchable = true, Text = r => r.Name },
        new() { Key = R.State, Label = "State", Kind = FieldKind.Choice, ChoiceOrder = [R.On, R.Off], Text = r => r.Enabled ? R.On : R.Off },
        new() { Key = R.Mode, Label = "Mode", Kind = FieldKind.Choice, ChoiceOrder = Enum.GetValues<RuleMode>().Select(MailFlowRule.ModeName).ToArray(),
            Text = r => MailFlowRule.ModeName(r.Mode) },
        new() { Key = R.When, Label = "When", Kind = FieldKind.Text, Searchable = true, Aliases = ["if", "condition"], Text = r => string.Join("; ", r.Conditions) },
        new() { Key = R.Does, Label = "What It Does", Kind = FieldKind.Text, Searchable = true, Aliases = ["action", "then"], Text = r => string.Join("; ", r.Actions) },
        new() { Key = R.Changed, Label = "Changed", Kind = FieldKind.Date, Date = r => r.Changed },
        new() { Key = R.ChangedBy, Label = "Changed By", Kind = FieldKind.Text, Searchable = true, Aliases = ["by"], Text = r => r.ChangedBy },
    ];

    static readonly ListQuery InOrder = ListQuery.Empty with { Sort = [new SortLevel(R.Order)] };

    static SavedView RuleView(string id, string name, params Condition[] where) =>
        new(id, name, InOrder with { Where = ConditionGroup.All(where) }, BuiltIn: true, Pinned: true);

    public static IReadOnlyList<SavedView> RuleViews { get; } =
    [
        RuleView("all", "All Rules"),
        RuleView("on", "On", new ChoiceCondition(R.State, [R.On], [])),
        RuleView("off", "Off", new ChoiceCondition(R.State, [R.Off], [])),
        RuleView("testing", "In Test Mode", new ChoiceCondition(R.Mode, [MailFlowRule.ModeName(RuleMode.Test), MailFlowRule.ModeName(RuleMode.TestWithPolicyTips)], [])),
    ];

    public static ListDefinition<MailFlowRule> Rules(Func<MailFlowRule, object> preview) => new()
    {
        Key = "rules",
        Title = "Mail Flow Rules",
        Noun = "rules",
        Fields = RuleFields,
        Id = r => r.Identity,
        Views = RuleViews,
        SearchHint = "Search names, conditions and actions… or try state:off mode:test",
        Preview = preview,
        Columns =
        [
            // The rule's circle already shows its place in the order; the column is there for those who want it.
            new() { Key = R.Order, Header = "Order", Cell = CellKind.Number, MinWidth = 80, DefaultWidth = 90, DefaultVisible = false, Number = r => r.Priority + 1 },
            new() { Key = R.Name, Header = "Rule", Cell = CellKind.Primary, MinWidth = 260, DefaultWidth = 320,
                Text = r => r.Name, SubtitleHeader = "When", Subtitle = r => r.Conditions.FirstOrDefault() is { } first ? $"When it {Lower(first)}" : "Every message",
                Initials = r => (r.Priority + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) },
            new() { Key = R.State, Header = "State", Cell = CellKind.Badge, MinWidth = 80, DefaultWidth = 90,
                Badge = r => r.Enabled ? (R.On, BadgeKind.Success) : (R.Off, BadgeKind.Neutral) },
            new() { Key = R.Mode, Header = "Mode", Cell = CellKind.Badge, MinWidth = 120, DefaultWidth = 170,
                Badge = r => (MailFlowRule.ModeName(r.Mode), r.Mode == RuleMode.Enforce ? BadgeKind.Info : BadgeKind.Warning) },
            new() { Key = R.Does, Header = "What It Does", Cell = CellKind.Text, MinWidth = 220, DefaultWidth = 360, Text = r => string.Join("; ", r.Actions) },
            new() { Key = R.Changed, Header = "Changed", Cell = CellKind.Date, MinWidth = 120, DefaultWidth = 130, DefaultVisible = false, Date = r => r.Changed },
        ],
    };

    static string Lower(string text) => text.Length == 0 ? text : char.ToLowerInvariant(text[0]) + text[1..];

    // ---- Block and allow lists --------------------------------------------------------------

    public static class L
    {
        public const string Value = "value";
        public const string Kind = "kind";
        public const string Action = "action";
        public const string Expires = "expires";
        public const string ExpiresInDays = "expiresin";
        public const string LastUsed = "lastused";
        public const string Notes = "notes";
        public const string ModifiedBy = "modifiedby";
        public const string Added = "added";
        public const string Source = "source";

        public const string Blocked = "Blocked";
        public const string Allowed = "Allowed";
    }

    static readonly string[] Kinds = Enum.GetValues<ListKind>().Select(AllowBlock.KindName).ToArray();

    /// <summary>Whole days until the entry expires (0 = today); null when it has no date.</summary>
    public static Func<DateTimeOffset> Today { get; set; } = () => DateTimeOffset.Now;

    static double? DaysLeft(ListEntry e) => e.Expires is { } at ? Math.Max(0, Math.Floor((at - Today()).TotalDays)) : null;

    public static IReadOnlyList<Field<ListEntry>> EntryFields { get; } =
    [
        new() { Key = L.Value, Label = "Entry", Kind = FieldKind.Text, Searchable = true, Aliases = ["sender", "domain", "url", "hash", "ip"], Text = e => e.Value },
        new() { Key = L.Kind, Label = "Kind", Kind = FieldKind.Choice, Aliases = ["type"], ChoiceOrder = Kinds, Text = e => e.KindText },
        new() { Key = L.Action, Label = "Action", Kind = FieldKind.Choice, ChoiceOrder = [L.Blocked, L.Allowed], Text = e => e.Block ? L.Blocked : L.Allowed },
        new() { Key = L.Expires, Label = "Expires", Kind = FieldKind.Date, EmptyLabel = "Never", Date = e => e.Expires },
        new() { Key = L.ExpiresInDays, Label = "Days Until It Expires", Kind = FieldKind.Number, Aliases = ["daysleft"], Number = DaysLeft },
        new() { Key = L.LastUsed, Label = "Last Matched", Kind = FieldKind.Date, Aliases = ["used"], Date = e => e.LastUsed },
        new() { Key = L.Notes, Label = "Notes", Kind = FieldKind.Text, Searchable = true, Aliases = ["note"], Text = e => e.Notes },
        new() { Key = L.ModifiedBy, Label = "Changed By", Kind = FieldKind.Text, Searchable = true, Aliases = ["by"], Text = e => e.ModifiedBy },
        new() { Key = L.Added, Label = "Added", Kind = FieldKind.Date, Aliases = ["created"], Date = e => e.Created },
        new() { Key = L.Source, Label = "Added From", Kind = FieldKind.Choice, EmptyLabel = "Not Recorded", Text = e => e.Source switch
            {
                "Submission" => "A Reported Message",
                "Tenant" => "Admin",
                "AdvancedDelivery" => "Advanced Delivery",
                var other => other,
            } },
    ];

    static readonly ListQuery ByEntry = ListQuery.Empty with { Sort = [new SortLevel(L.Kind), new SortLevel(L.Value)] };

    static SavedView EntryView(string id, string name, bool pinned, params Condition[] where) =>
        new(id, name, ByEntry with { Where = ConditionGroup.All(where) }, BuiltIn: true, Pinned: pinned);

    static ChoiceCondition IsKind(ListKind kind) => new(L.Kind, [AllowBlock.KindName(kind)], []);

    public static IReadOnlyList<SavedView> EntryViews { get; } =
    [
        EntryView("all", "All", true),
        EntryView("blocked", "Blocked", true, new ChoiceCondition(L.Action, [L.Blocked], [])),
        EntryView("allowed", "Allowed", true, new ChoiceCondition(L.Action, [L.Allowed], [])),
        EntryView("expiring", "Expiring Within 7 Days", true, new NumberCondition(L.ExpiresInDays, null, 7)),
        EntryView("senders", "Senders and Domains", false, IsKind(ListKind.Sender)),
        EntryView("urls", "Links", false, IsKind(ListKind.Url)),
        EntryView("files", "Files", false, IsKind(ListKind.File)),
        EntryView("ips", "IP Addresses", false, IsKind(ListKind.IP)),
        EntryView("spoof", "Spoofed Senders", false, IsKind(ListKind.Spoof)),
    ];

    public static ListDefinition<ListEntry> Entries(Func<ListEntry, object> preview) => new()
    {
        Key = "allowblock",
        Title = "Block and Allow Lists",
        Noun = "entries",
        Fields = EntryFields,
        Id = e => $"{e.Kind}:{e.Identity}",
        Views = EntryViews,
        SearchHint = "Search entries and notes… or try action:blocked kind:link",
        Preview = preview,
        Columns =
        [
            new() { Key = L.Value, Header = "Entry", Cell = CellKind.Primary, MinWidth = 280, DefaultWidth = 360,
                Text = e => e.Value, SubtitleHeader = "Notes", Subtitle = e => e.Kind == ListKind.Spoof ? $"Sent by {e.Infrastructure}" : e.Notes,
                Initials = e => e.Kind switch { ListKind.Sender => "@", ListKind.Url => "↗", ListKind.File => "F", ListKind.IP => "IP", _ => "S" } },
            new() { Key = L.Kind, Header = "Kind", Cell = CellKind.Text, MinWidth = 140, DefaultWidth = 160, Text = e => e.KindText },
            new() { Key = L.Action, Header = "Action", Cell = CellKind.Badge, MinWidth = 100, DefaultWidth = 110,
                Badge = e => e.Block ? (L.Blocked, BadgeKind.Danger) : (L.Allowed, BadgeKind.Success) },
            new() { Key = L.Expires, Header = "Expires", Cell = CellKind.Text, MinWidth = 150, DefaultWidth = 180, Text = e => e.ExpiryText },
            new() { Key = L.LastUsed, Header = "Last Matched", Cell = CellKind.Date, MinWidth = 130, DefaultWidth = 140, Date = e => e.LastUsed, EmptyText = "Not Yet" },
            new() { Key = L.ModifiedBy, Header = "Changed By", Cell = CellKind.Text, MinWidth = 160, DefaultWidth = 200, DefaultVisible = false, Text = e => e.ModifiedBy },
            new() { Key = L.Added, Header = "Added", Cell = CellKind.Date, MinWidth = 120, DefaultWidth = 130, DefaultVisible = false, Date = e => e.Created },
        ],
    };

    // ---- Reported messages and submissions (12d) --------------------------------------------

    public static class S
    {
        public const string Created = "created";
        public const string Subject = "subject";
        public const string Source = "source";
        public const string Category = "category";
        public const string Result = "result";
        public const string Reporter = "reporter";
        public const string Recipient = "recipient";
        public const string Sender = "sender";
        public const string Kind = "kind";
        public const string Review = "review";

        public const string ByPeople = "Reported by People";
        public const string ByAdmins = "Sent by Admins";
        public const string Reviewed = "Reviewed";
        public const string NotReviewed = "Not Reviewed";
        public const string CantReview = "Not Applicable";
    }

    static string SourceOf(ThreatSubmission s) => s.ByUser ? S.ByPeople : S.ByAdmins;

    public static string ReviewOf(ThreatSubmission s) => !s.CanReview ? S.CantReview : s.IsReviewed ? S.Reviewed : S.NotReviewed;

    static string KindOf(ThreatSubmission s) => s.Kind switch { "url" => "Link", "file" => "File", _ => "Email" };

    /// <summary>Microsoft's verdict as the list shows it (still running: "Being Analyzed").</summary>
    public static string ResultOf(ThreatSubmission s) => s.Status is "running" or "notStarted" ? "Being Analyzed" : ThreatSubmission.CategoryText(s.ResultCategory);

    public static IReadOnlyList<Field<ThreatSubmission>> SubmissionFields { get; } =
    [
        new() { Key = S.Created, Label = "Reported", Kind = FieldKind.Date, Aliases = ["date", "when"], Date = s => s.Created },
        new() { Key = S.Subject, Label = "Subject", Kind = FieldKind.Text, Searchable = true, Text = s => s.Subject },
        new() { Key = S.Source, Label = "Who Sent It", Kind = FieldKind.Choice, ChoiceOrder = [S.ByPeople, S.ByAdmins], Text = SourceOf },
        new() { Key = S.Category, Label = "Reported As", Kind = FieldKind.Choice, Aliases = ["as"], ChoiceOrder = ["Phishing", "Spam", "Malware", "Not Junk"],
            Text = s => ThreatSubmission.CategoryText(s.Category) },
        new() { Key = S.Result, Label = "Microsoft Says", Kind = FieldKind.Choice, Aliases = ["verdict"], Text = ResultOf },
        new() { Key = S.Review, Label = "Review", Kind = FieldKind.Choice, ChoiceOrder = [S.NotReviewed, S.Reviewed, S.CantReview], Text = ReviewOf },
        new() { Key = S.Reporter, Label = "Reported By", Kind = FieldKind.Text, Searchable = true, Aliases = ["by"], Text = s => s.CreatedBy },
        new() { Key = S.Sender, Label = "Sender", Kind = FieldKind.Text, Searchable = true, Aliases = ["from"], Text = s => s.Sender },
        new() { Key = S.Recipient, Label = "Recipient", Kind = FieldKind.Text, Searchable = true, Aliases = ["to"], Text = s => s.Recipient },
        new() { Key = S.Kind, Label = "Kind", Kind = FieldKind.Choice, ChoiceOrder = ["Email", "Link", "File"], Text = KindOf },
    ];

    static readonly ListQuery SubmissionsNewest = ListQuery.Empty with { Sort = [new SortLevel(S.Created, Descending: true)] };

    static SavedView SubmissionView(string id, string name, bool pinned, params Condition[] where) =>
        new(id, name, SubmissionsNewest with { Where = ConditionGroup.All(where) }, BuiltIn: true, Pinned: pinned);

    public static IReadOnlyList<SavedView> SubmissionViews { get; } =
    [
        SubmissionView("people", S.ByPeople, true, new ChoiceCondition(S.Source, [S.ByPeople], [])),
        SubmissionView("toreview", "To Review", true, new ChoiceCondition(S.Review, [S.NotReviewed], [])),
        SubmissionView("phishing", "Reported as Phishing", true, new ChoiceCondition(S.Category, ["Phishing"], [])),
        SubmissionView("admins", S.ByAdmins, true, new ChoiceCondition(S.Source, [S.ByAdmins], [])),
        SubmissionView("all", "All", false),
    ];

    static (string, BadgeKind) CategoryBadge(ThreatSubmission s) => ThreatSubmission.CategoryText(s.Category) switch
    {
        "Phishing" or "Malware" => (ThreatSubmission.CategoryText(s.Category), BadgeKind.Danger),
        "Spam" => (ThreatSubmission.CategoryText(s.Category), BadgeKind.Warning),
        var text => (text, BadgeKind.Neutral),
    };

    static (string, BadgeKind) ResultBadge(ThreatSubmission s) => ResultOf(s) switch
    {
        "Being Analyzed" or "No Result Yet" => (ResultOf(s), BadgeKind.Info),
        "Phishing" or "Malware" or "Threats Found" or "Impersonation" or "Spoofing" => (ResultOf(s), BadgeKind.Danger),
        "Spam" or "Bulk" => (ResultOf(s), BadgeKind.Warning),
        "Not Junk" or "No Threats Found" => (ResultOf(s), BadgeKind.Success),
        var text => (text, BadgeKind.Neutral),
    };

    public static ListDefinition<ThreatSubmission> Submissions(Func<ThreatSubmission, object> preview) => new()
    {
        Key = "submissions",
        Title = "Reported Messages",
        Noun = "reports",
        Fields = SubmissionFields,
        Id = s => s.Id,
        Views = SubmissionViews,
        SearchHint = "Search subjects, senders, who reported… or try as:phishing review:\"not reviewed\"",
        Preview = preview,
        Columns =
        [
            new() { Key = S.Subject, Header = "Reported", Cell = CellKind.Primary, MinWidth = 260, DefaultWidth = 360,
                Text = s => s.Subject, Subtitle = s => s.Sender is { } from ? $"From {from}" : KindOf(s), SubtitleHeader = "Sender", SubtitleExport = s => s.Sender, Initials = s => Display.Initials(s.Sender ?? s.Subject) },
            new() { Key = S.Category, Header = "Reported As", Cell = CellKind.Badge, MinWidth = 120, DefaultWidth = 140, Badge = CategoryBadge },
            new() { Key = S.Result, Header = "Microsoft Says", Cell = CellKind.Badge, MinWidth = 140, DefaultWidth = 170, Badge = ResultBadge },
            new() { Key = S.Reporter, Header = "Reported By", Cell = CellKind.Text, MinWidth = 160, DefaultWidth = 220, Text = s => s.CreatedBy },
            new() { Key = S.Review, Header = "Review", Cell = CellKind.Text, MinWidth = 110, DefaultWidth = 130, Text = ReviewOf },
            new() { Key = S.Created, Header = "When", Cell = CellKind.Date, MinWidth = 120, DefaultWidth = 140, Date = s => s.Created },
            new() { Key = S.Recipient, Header = "Recipient", Cell = CellKind.Text, MinWidth = 160, DefaultWidth = 220, DefaultVisible = false, Text = s => s.Recipient },
            new() { Key = S.Kind, Header = "Kind", Cell = CellKind.Text, MinWidth = 80, DefaultWidth = 90, DefaultVisible = false, Text = KindOf },
        ],
    };

    // ---- Spoofed senders (12e) --------------------------------------------------------------

    public static class P
    {
        public const string Spoofed = "spoofed";
        public const string Infrastructure = "infrastructure";
        public const string Messages = "messages";
        public const string LastSeen = "lastseen";
        public const string Type = "type";
        public const string Verdict = "verdict";

        public const string Own = "Your Own Domain";
        public const string Other = "Another Domain";
        public const string Allowed = "Allowed";
        public const string Blocked = "Treated as Spoofing";
    }

    public static IReadOnlyList<Field<SpoofedSender>> SpoofFields { get; } =
    [
        new() { Key = P.Spoofed, Label = "Sending As", Kind = FieldKind.Text, Searchable = true, Aliases = ["as", "domain"], Text = s => s.SpoofedUser },
        new() { Key = P.Infrastructure, Label = "Sent From", Kind = FieldKind.Text, Searchable = true, Aliases = ["from"], Text = s => s.Infrastructure },
        new() { Key = P.Messages, Label = "Messages", Kind = FieldKind.Number, Number = s => s.Messages },
        new() { Key = P.LastSeen, Label = "Last Seen", Kind = FieldKind.Date, Date = s => s.LastSeen },
        new() { Key = P.Type, Label = "Whose Domain", Kind = FieldKind.Choice, ChoiceOrder = [P.Own, P.Other], Text = s => s.IsInternal ? P.Own : P.Other },
        new() { Key = P.Verdict, Label = "Microsoft's Verdict", Kind = FieldKind.Choice, ChoiceOrder = [P.Allowed, P.Blocked], Text = s => s.IsAllowed ? P.Allowed : P.Blocked },
    ];

    static readonly ListQuery SpoofLatest = ListQuery.Empty with { Sort = [new SortLevel(P.LastSeen, Descending: true)] };

    static SavedView SpoofView(string id, string name, bool pinned, params Condition[] where) =>
        new(id, name, SpoofLatest with { Where = ConditionGroup.All(where) }, BuiltIn: true, Pinned: pinned);

    public static IReadOnlyList<SavedView> SpoofViews { get; } =
    [
        SpoofView("own", "Sending as You", true, new ChoiceCondition(P.Type, [P.Own], [])),
        SpoofView("blocked", P.Blocked, true, new ChoiceCondition(P.Verdict, [P.Blocked], [])),
        SpoofView("other", "Sending as Others", true, new ChoiceCondition(P.Type, [P.Other], [])),
        SpoofView("all", "All", false),
    ];

    public static ListDefinition<SpoofedSender> Spoofed(Func<SpoofedSender, object> preview) => new()
    {
        Key = "spoofed",
        Title = "Spoofed Senders",
        Noun = "senders",
        Fields = SpoofFields,
        Id = s => $"{s.SpoofedUser}|{s.Infrastructure}|{s.SpoofType}",
        Views = SpoofViews,
        SearchHint = "Search domains and the servers sending as them… or try verdict:allowed",
        Preview = preview,
        Columns =
        [
            new() { Key = P.Spoofed, Header = "Sending As", Cell = CellKind.Primary, MinWidth = 220, DefaultWidth = 280,
                Text = s => s.SpoofedUser, Subtitle = s => $"From {s.Infrastructure}", SubtitleHeader = "Sending Infrastructure", SubtitleExport = s => s.Infrastructure, Initials = s => Display.Initials(s.SpoofedUser) },
            new() { Key = P.Type, Header = "Whose Domain", Cell = CellKind.Text, MinWidth = 130, DefaultWidth = 150, Text = s => s.IsInternal ? P.Own : P.Other },
            new() { Key = P.Verdict, Header = "Microsoft's Verdict", Cell = CellKind.Badge, MinWidth = 150, DefaultWidth = 180,
                Badge = s => s.IsAllowed ? (P.Allowed, BadgeKind.Success) : (P.Blocked, BadgeKind.Warning) },
            new() { Key = P.Messages, Header = "Messages", Cell = CellKind.Number, MinWidth = 90, DefaultWidth = 110, Number = s => s.Messages },
            new() { Key = P.LastSeen, Header = "Last Seen", Cell = CellKind.Date, MinWidth = 120, DefaultWidth = 140, Date = s => s.LastSeen },
        ],
    };

    // ---- Email authentication ---------------------------------------------------------------

    public static class A
    {
        public const string Domain = "domain";
        public const string State = "state";
        public const string Kind = "kind";
        public const string Spf = "spf";
        public const string Dkim = "dkim";
        public const string Dmarc = "dmarc";
        public const string Mx = "mx";

        public const string Problem = "Needs Attention";
        public const string Warning = "Could Be Better";
        public const string Good = "All Good";

        public const string Default = "Default Domain";
        public const string Initial = "Microsoft's Initial Domain";
        public const string Other = "Your Domain";
    }

    static string StateOf(CheckState state) => state switch { CheckState.Problem => A.Problem, CheckState.Warning => A.Warning, _ => A.Good };

    static BadgeKind KindOf(CheckState state) => state switch
    {
        CheckState.Good => BadgeKind.Success,
        CheckState.Warning => BadgeKind.Warning,
        CheckState.Problem => BadgeKind.Danger,
        _ => BadgeKind.Neutral,
    };

    static string DomainKind(MailDomain d) => d.IsDefault ? A.Default : d.IsInitial ? A.Initial : A.Other;

    /// <summary>One check's state as the list shows it, by the name in its brackets ("Who May Send (SPF)"); empty when the domain has no such check.</summary>
    static DomainCheck? CheckOf(MailDomain d, string name) => d.Checks.FirstOrDefault(c => c.Check.Contains($"({name})", StringComparison.OrdinalIgnoreCase));

    static (string, BadgeKind) CheckBadge(MailDomain d, string name) => CheckOf(d, name) is { } c ? (c.Summary, KindOf(c.State)) : ("", BadgeKind.Neutral);

    static string CheckWord(MailDomain d, string name) => CheckOf(d, name) is { } c ? StateOf(c.State) : "";

    public static IReadOnlyList<Field<MailDomain>> DomainFields { get; } =
    [
        new() { Key = A.Domain, Label = "Domain", Kind = FieldKind.Text, Searchable = true, Aliases = ["name"], Text = d => d.Name },
        new() { Key = A.State, Label = "Overall", Kind = FieldKind.Choice, ChoiceOrder = [A.Problem, A.Warning, A.Good], Aliases = ["status"], Text = d => StateOf(d.Worst) },
        new() { Key = A.Kind, Label = "Kind", Kind = FieldKind.Choice, ChoiceOrder = [A.Default, A.Other, A.Initial], Text = DomainKind },
        new() { Key = A.Spf, Label = "SPF", Kind = FieldKind.Choice, ChoiceOrder = [A.Problem, A.Warning, A.Good], Text = d => CheckWord(d, "SPF") },
        new() { Key = A.Dkim, Label = "DKIM", Kind = FieldKind.Choice, ChoiceOrder = [A.Problem, A.Warning, A.Good], Text = d => CheckWord(d, "DKIM") },
        new() { Key = A.Dmarc, Label = "DMARC", Kind = FieldKind.Choice, ChoiceOrder = [A.Problem, A.Warning, A.Good], Text = d => CheckWord(d, "DMARC") },
        new() { Key = A.Mx, Label = "Mail Arrives (MX)", Kind = FieldKind.Choice, ChoiceOrder = [A.Problem, A.Warning, A.Good], Aliases = ["mx"], Text = d => CheckWord(d, "MX") },
    ];

    /// <summary>Problems first, then warnings, then the rest, each by name.</summary>
    static readonly ListQuery WorstFirst = ListQuery.Empty with { Sort = [new SortLevel(A.State), new SortLevel(A.Domain)] };

    public static IReadOnlyList<SavedView> DomainViews { get; } =
    [
        new("attention", A.Problem, WorstFirst with { Where = ConditionGroup.All(new ChoiceCondition(A.State, [A.Problem, A.Warning], [])) }, BuiltIn: true, Pinned: true),
        new("good", A.Good, WorstFirst with { Where = ConditionGroup.All(new ChoiceCondition(A.State, [A.Good], [])) }, BuiltIn: true, Pinned: true),
        new("all", "All Domains", WorstFirst, BuiltIn: true, Pinned: true),
    ];

    public static ListDefinition<MailDomain> Domains(Func<MailDomain, object> preview) => new()
    {
        Key = "mailauth",
        Title = "Email Authentication",
        Noun = "domains",
        Fields = DomainFields,
        Id = d => d.Name,
        Views = DomainViews,
        SearchHint = "Search domains… or try spf:\"needs attention\"",
        Preview = preview,
        Columns =
        [
            new() { Key = A.Domain, Header = "Domain", Cell = CellKind.Primary, MinWidth = 220, DefaultWidth = 280,
                Text = d => d.Name, SubtitleHeader = "Domain Role", Subtitle = d => d.IsDefault || d.IsInitial ? DomainKind(d) : "", Initials = d => Display.Initials(d.Name) },
            new() { Key = A.State, Header = "Overall", Cell = CellKind.Badge, MinWidth = 130, DefaultWidth = 150, Badge = d => (StateOf(d.Worst), KindOf(d.Worst)) },
            new() { Key = A.Spf, Header = "SPF", Cell = CellKind.Badge, MinWidth = 120, DefaultWidth = 160, Badge = d => CheckBadge(d, "SPF") },
            new() { Key = A.Dkim, Header = "DKIM", Cell = CellKind.Badge, MinWidth = 120, DefaultWidth = 160, Badge = d => CheckBadge(d, "DKIM") },
            new() { Key = A.Dmarc, Header = "DMARC", Cell = CellKind.Badge, MinWidth = 120, DefaultWidth = 160, Badge = d => CheckBadge(d, "DMARC") },
            new() { Key = A.Mx, Header = "Mail Arrives (MX)", Cell = CellKind.Badge, MinWidth = 130, DefaultWidth = 170, Badge = d => CheckBadge(d, "MX") },
            new() { Key = A.Kind, Header = "Kind", Cell = CellKind.Text, MinWidth = 120, DefaultWidth = 170, DefaultVisible = false, Text = DomainKind },
        ],
    };

    // ---- Connectors -------------------------------------------------------------------------

    public static class N
    {
        public const string Name = "name";
        public const string Direction = "direction";
        public const string State = "state";
        public const string With = "with";
        public const string Changed = "changed";

        public const string In = "Into Microsoft 365";
        public const string Out = "Out of Microsoft 365";
        public const string On = "On";
        public const string Off = "Off";
        public const string Own = "Your Own Mail Servers";
        public const string Partner = "A Partner or Service";
    }

    static string WithOf(MailConnector c) => c.Kind == "OnPremises" ? N.Own : N.Partner;

    public static IReadOnlyList<Field<MailConnector>> ConnectorFields { get; } =
    [
        new() { Key = N.Name, Label = "Name", Kind = FieldKind.Text, Searchable = true, Text = c => c.Name },
        new() { Key = N.Direction, Label = "Direction", Kind = FieldKind.Choice, ChoiceOrder = [N.In, N.Out], Text = c => c.Direction },
        new() { Key = N.State, Label = "State", Kind = FieldKind.Choice, ChoiceOrder = [N.On, N.Off], Aliases = ["status"], Text = c => c.Enabled ? N.On : N.Off },
        new() { Key = N.With, Label = "Connects With", Kind = FieldKind.Choice, ChoiceOrder = [N.Own, N.Partner], Text = WithOf },
        new() { Key = N.Changed, Label = "Changed", Kind = FieldKind.Date, Date = c => c.Changed },
    ];

    static readonly ListQuery ByDirection = ListQuery.Empty with { Sort = [new SortLevel(N.Direction), new SortLevel(N.Name)] };

    public static IReadOnlyList<SavedView> ConnectorViews { get; } =
    [
        new("all", "All Connectors", ByDirection, BuiltIn: true, Pinned: true),
        new("in", "Into Microsoft 365", ByDirection with { Where = ConditionGroup.All(new ChoiceCondition(N.Direction, [N.In], [])) }, BuiltIn: true, Pinned: true),
        new("out", "Out of Microsoft 365", ByDirection with { Where = ConditionGroup.All(new ChoiceCondition(N.Direction, [N.Out], [])) }, BuiltIn: true, Pinned: true),
        new("off", "Turned Off", ByDirection with { Where = ConditionGroup.All(new ChoiceCondition(N.State, [N.Off], [])) }, BuiltIn: true, Pinned: false),
    ];

    public static ListDefinition<MailConnector> Connectors(Func<MailConnector, object> preview) => new()
    {
        Key = "connectors",
        Title = "Connectors",
        Noun = "connectors",
        Fields = ConnectorFields,
        Id = c => $"{(c.Inbound ? "in" : "out")}|{c.Name}",
        Views = ConnectorViews,
        SearchHint = "Search connectors… or try state:off",
        Preview = preview,
        Columns =
        [
            new() { Key = N.Name, Header = "Connector", Cell = CellKind.Primary, MinWidth = 240, DefaultWidth = 320,
                Text = c => c.Name, Subtitle = c => c.Comment ?? "", SubtitleHeader = "Comment", Initials = c => Display.Initials(c.Name) },
            new() { Key = N.Direction, Header = "Direction", Cell = CellKind.Text, MinWidth = 150, DefaultWidth = 180, Text = c => c.Direction },
            new() { Key = N.State, Header = "State", Cell = CellKind.Badge, MinWidth = 80, DefaultWidth = 100,
                Badge = c => c.Enabled ? (N.On, BadgeKind.Success) : (N.Off, BadgeKind.Neutral) },
            new() { Key = N.With, Header = "Connects With", Cell = CellKind.Text, MinWidth = 160, DefaultWidth = 190, Text = WithOf },
            new() { Key = N.Changed, Header = "Changed", Cell = CellKind.Date, MinWidth = 110, DefaultWidth = 130, Date = c => c.Changed },
        ],
    };

    // ---- Message trace ----------------------------------------------------------------------

    public static class T
    {
        public const string Received = "received";
        public const string Sender = "sender";
        public const string Recipient = "recipient";
        public const string Subject = "subject";
        public const string Status = "status";
        public const string Size = "size";
    }

    /// <summary>Message trace statuses, in the order an admin usually looks for them.</summary>
    public static readonly string[] TraceStatuses = ["Delivered", "Failed", "Pending", "Quarantined", "FilteredAsSpam", "Expanded", "Resolved", "GettingStatus"];

    public static string StatusText(string status) => status switch
    {
        "FilteredAsSpam" => "Filtered as Spam",
        "GettingStatus" => "Getting Status",
        _ => status,
    };

    public static IReadOnlyList<Field<TracedMessage>> TraceFields { get; } =
    [
        new() { Key = T.Received, Label = "Received", Kind = FieldKind.Date, Aliases = ["date", "when"], Date = m => m.Received },
        new() { Key = T.Sender, Label = "Sender", Kind = FieldKind.Text, Searchable = true, Aliases = ["from"], Text = m => m.Sender },
        new() { Key = T.Recipient, Label = "Recipient", Kind = FieldKind.Text, Searchable = true, Aliases = ["to"], Text = m => m.Recipient },
        new() { Key = T.Subject, Label = "Subject", Kind = FieldKind.Text, Searchable = true, Text = m => m.Subject },
        new() { Key = T.Status, Label = "Status", Kind = FieldKind.Choice, ChoiceOrder = TraceStatuses.Select(StatusText).ToArray(), Text = m => StatusText(m.Status) },
        new() { Key = T.Size, Label = "Size (KB)", Kind = FieldKind.Number, Number = m => m.Size is { } s ? Math.Round(s / 1024.0) : null },
    ];

    static readonly ListQuery TraceNewest = ListQuery.Empty with { Sort = [new SortLevel(T.Received, Descending: true)] };

    static SavedView TraceView(string id, string name, params string[] statuses) =>
        new(id, name, statuses.Length == 0 ? TraceNewest : TraceNewest with { Where = ConditionGroup.All(new ChoiceCondition(T.Status, statuses.Select(StatusText).ToArray(), [])) },
            BuiltIn: true, Pinned: true);

    public static IReadOnlyList<SavedView> TraceViews { get; } =
    [
        TraceView("all", "All"),
        TraceView("failed", "Failed", "Failed"),
        TraceView("quarantined", "Quarantined or Spam", "Quarantined", "FilteredAsSpam"),
        TraceView("pending", "Pending", "Pending", "GettingStatus"),
        TraceView("delivered", "Delivered", "Delivered"),
    ];

    static (string, BadgeKind) TraceBadge(TracedMessage m) => m.Status switch
    {
        "Delivered" or "Expanded" or "Resolved" => (StatusText(m.Status), BadgeKind.Success),
        "Failed" => (StatusText(m.Status), BadgeKind.Danger),
        "Quarantined" or "FilteredAsSpam" => (StatusText(m.Status), BadgeKind.Warning),
        _ => (StatusText(m.Status), BadgeKind.Info),
    };

    public static ListDefinition<TracedMessage> Trace(Func<TracedMessage, object> preview) => new()
    {
        Key = "trace",
        Title = "Message Trace",
        Noun = "messages",
        Fields = TraceFields,
        Id = m => m.TraceId + "|" + m.Recipient,
        Views = TraceViews,
        SearchHint = "Filter these results… or try status:failed",
        Preview = preview,
        Columns =
        [
            new() { Key = T.Subject, Header = "Message", Cell = CellKind.Primary, MinWidth = 280, DefaultWidth = 380,
                Text = m => m.Subject, Subtitle = m => $"From {m.Sender}", SubtitleHeader = "Sender", SubtitleExport = m => m.Sender, Initials = m => Display.Initials(m.Sender) },
            new() { Key = T.Recipient, Header = "To", Cell = CellKind.Text, MinWidth = 180, DefaultWidth = 240, Text = m => m.Recipient },
            new() { Key = T.Status, Header = "Status", Cell = CellKind.Badge, MinWidth = 130, DefaultWidth = 150, Badge = TraceBadge },
            new() { Key = T.Received, Header = "Received", Cell = CellKind.Date, MinWidth = 130, DefaultWidth = 150, Date = m => m.Received },
            new() { Key = T.Size, Header = "Size (KB)", Cell = CellKind.Number, MinWidth = 90, DefaultWidth = 100, DefaultVisible = false,
                Number = m => m.Size is { } s ? Math.Round(s / 1024.0) : null },
        ],
    };
}
