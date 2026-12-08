using CommunityToolkit.Mvvm.Input;
using Tenantry.Core.Capabilities;
using Tenantry.Core.Changes;
using Tenantry.Core.Directory;
using Tenantry.ViewModels.Lists;
using Tenantry.ViewModels.Records;

namespace Tenantry.ViewModels;

/// <summary>A group member as the record page shows it, with the name looked up locally.</summary>
/// <param name="Access">For a mailbox: what this person can do ("Full access, Send as").</param>
/// <param name="Contact">A mail contact on a list, which opens its contact page.</param>
public sealed record MemberRow(string Name, string? Detail, string TypeText, BadgeKind TypeKind, UserSummary? User, GroupSummary? Group, string? Access = null,
    ContactSummary? Contact = null)
{
    public bool CanOpen => User is not null || Group is not null || Contact is not null;

    public bool HasAccess => !string.IsNullOrEmpty(Access);
}

/// <summary>The local copy by id (for naming group members) and in full (for the people pickers).</summary>
public interface IDirectoryIndex
{
    UserSummary? User(string id);
    GroupSummary? Group(string id);
    IEnumerable<UserSummary> AllUsers { get; }
    IEnumerable<GroupSummary> AllGroups { get; }

    /// <summary>Someone by sign-in name (any case). The app's index looks it up; this default scans.</summary>
    UserSummary? UserByUpn(string upn) => AllUsers.FirstOrDefault(u => string.Equals(u.UserPrincipalName, upn, StringComparison.OrdinalIgnoreCase));

    /// <summary>A device by its Entra object id (a group's device members), when devices are held locally.</summary>
    DeviceSummary? Device(string id) => null;

    /// <summary>A mail contact by its Entra object id (a list's outside members), when contacts are held locally.</summary>
    ContactSummary? Contact(string id) => null;

    /// <summary>Every mail contact held locally (for adding them to lists).</summary>
    IEnumerable<ContactSummary> AllContacts => [];
}

/// <summary>An empty local copy, for records shown without one (tests, demos of a single page).</summary>
public sealed class EmptyIndex : IDirectoryIndex
{
    public static readonly EmptyIndex Instance = new();

    public UserSummary? User(string id) => null;
    public GroupSummary? Group(string id) => null;
    public IEnumerable<UserSummary> AllUsers => [];
    public IEnumerable<GroupSummary> AllGroups => [];
}

/// <summary>
/// A group's or shared mailbox's record, as a page or in the preview pane. Owners, members and
/// people with access are edited in <see cref="People"/>: inline on the page, in a popup from
/// the preview's Manage button.
/// </summary>
public sealed partial class GroupDetailViewModel : TabViewModel, IDisposable, IRefreshablePage
{
    const int PreviewMembers = 12;

    readonly IDirectoryIndex _index;
    readonly Action<UserSummary> _openUser;
    readonly Action<GroupSummary> _openGroup;
    readonly Action<DialogViewModel>? _openDialog;
    readonly Action? _closeDialog;
    readonly Action<ContactSummary>? _openContact;
    readonly ChangePipeline? _pipeline;
    readonly Availability _canEdit;

    /// <param name="openContact">Opens a contact on the list.</param>
    /// <param name="newContact">Opens New Contact for this list, with an address already typed or not (an outside address it then sends to).</param>
    public GroupDetailViewModel(GroupSummary group, IDirectoryIndex index, Action<UserSummary>? openUser = null, Action<GroupSummary>? openGroup = null,
        ChangePipeline? pipeline = null, Availability? canEdit = null, Action<DialogViewModel>? openDialog = null, Action? closeDialog = null,
        Action<ContactSummary>? openContact = null, Action<GroupSummary, string?>? newContact = null, IGroupRecords? groupRecords = null)
    {
        _openContact = openContact;
        _index = index;
        _openUser = openUser ?? (_ => { });
        _openGroup = openGroup ?? (_ => { });
        _openDialog = openDialog;
        _closeDialog = closeDialog;
        Group = group;
        Members = Rows(group);
        // Opening someone from the popup closes it first, so their page isn't hidden behind it.
        People = new GroupPeopleEditor(group, index, pipeline, canEdit ?? Availability.No("Editing isn't available here"),
            u => { _closeDialog?.Invoke(); _openUser(u); },
            g => { _closeDialog?.Invoke(); _openGroup(g); },
            openContact is null ? null : c => { _closeDialog?.Invoke(); openContact(c); });
        _pipeline = pipeline;
        _canEdit = canEdit ?? Availability.No("Editing isn't available here");
        // A group's settings are edited here; a mailbox's live on its account (a user object), shown
        // here as its General and Mail tabs so nothing needs the Users page.
        if (!group.IsMailbox)
            Settings = new GroupSettingsEditor(group, index, pipeline, _canEdit, groupRecords, groupRecords as IUserRecords);
        else if (Account is { } account)
        {
            var userRecords = groupRecords as IUserRecords;
            MailboxGeneral = new AccountSection(account, userRecords, pipeline, _canEdit, index);
            MailboxMail = new MailSection(account, userRecords, pipeline, _canEdit, index, () => OpenConvert(userRecords));
        }
        if (pipeline is not null)
            pipeline.Changed += OnPendingChanged;
        if (newContact is not null && GroupAccess.TakesContacts(group))
            People.NewContact = typed => { _closeDialog?.Invoke(); newContact(Group, typed); };
        if (pipeline is not null && openDialog is not null && closeDialog is not null)
            People.ImportMembers = () => openDialog(new DialogViewModel("Add Members from CSV", Group.DisplayName,
                new ImportMembersViewModel(Group, pipeline, index, closeDialog)));
    }

    public GroupSummary Group { get; private set; }

    public override string Title => Group.DisplayName;

    public string Initials => Display.Initials(Group.DisplayName);

    public string TypeText => GroupList.TypeBadge(Group.Kind).Text;
    public BadgeKind TypeKind => GroupList.TypeBadge(Group.Kind).Kind;

    public string MembershipText => Group.IsDynamic ? "Dynamic Membership" : Group.SyncedFromOnPremises ? "Synced from On-Premises AD" : "Assigned Membership";
    public bool ShowMembership => !Group.IsMailbox;
    public bool IsTeam => Group.IsTeam;
    public bool IsMailbox => Group.IsMailbox;

    /// <summary>A mailbox's own account (a user object), for its sign-in and license settings.</summary>
    public UserSummary? Account => Group.IsMailbox ? _index.User(Group.Id) : null;

    public bool HasAccount => Account is not null;

    public string MembersHeading => Group.IsMailbox ? "People With Access" : "Members";

    int _selectedArea;

    /// <summary>
    /// The page's open tab: 0 people (where it opens), then for a group 1 settings, 2 mail, 3 lifecycle
    /// and licenses; for a shared mailbox 4 general, 5 mail (the group tabs are hidden).
    /// </summary>
    public int SelectedArea
    {
        get => _selectedArea;
        set
        {
            if (SetProperty(ref _selectedArea, value))
                LoadArea(value);
        }
    }

    /// <summary>The owners, members or people with access, editable.</summary>
    public GroupPeopleEditor People { get; }

    /// <summary>The group's own settings (name, description, alias, privacy, membership, delete); null for a mailbox.</summary>
    public GroupSettingsEditor? Settings { get; }

    public bool HasSettings => Settings is not null;

    /// <summary>A shared mailbox's name, contact details and sign-in name (its account's), editable; null for a group.</summary>
    public AccountSection? MailboxGeneral { get; }

    /// <summary>A shared mailbox's mail settings (forwarding, Sent Items, automatic replies, limits, …); null for a group.</summary>
    public MailSection? MailboxMail { get; }

    public bool HasMailboxTabs => MailboxGeneral is not null;

    public const int MailboxGeneralArea = 4;
    public const int MailboxMailArea = 5;

    /// <summary>The mailbox's tabs read live when first opened.</summary>
    void LoadArea(int area)
    {
        RecordSection? section = area switch { MailboxGeneralArea => MailboxGeneral, MailboxMailArea => MailboxMail, _ => null };
        _ = section?.LoadAsync();
    }

    void OpenConvert(IUserRecords? records)
    {
        if (_pipeline is not null && _canEdit.IsAvailable && Account is { Mailbox: not null } account)
            _openDialog?.Invoke(new DialogViewModel("Convert Mailbox", account.DisplayName,
                new ConvertMailboxViewModel(account, records, _pipeline, () => _closeDialog?.Invoke())));
    }

    // ---- Delete (shared mailbox) --------------------------------------------------------

    DeleteMailbox? PendingMailboxDelete => _pipeline?.PendingFor(Group.Id, "delete") as DeleteMailbox;

    public bool HasPendingMailboxDelete => PendingMailboxDelete is not null;

    public bool CanDeleteMailbox => Group.IsMailbox && HasAccount && _pipeline is not null && _canEdit.IsAvailable;

    public string DeleteMailboxTip => !_canEdit.IsAvailable ? _canEdit.Reason ?? "Editing isn't available here"
        : !HasAccount ? "The mailbox's account isn't in the local copy yet; refresh Users first."
        : "Delete the mailbox and its account (you type its name to confirm). It can be restored for 30 days from Organization, Deleted Users.";

    [RelayCommand]
    void DeleteMailbox()
    {
        if (!CanDeleteMailbox)
            return;
        if (PendingMailboxDelete is { } pending)
            _pipeline!.Unstage(pending);
        else
            _pipeline!.Stage(new Tenantry.Core.Changes.DeleteMailbox(GroupAccess.Target(Group), $"{Group.DisplayName} ({Group.Mail ?? "no address"})"));
    }

    void OnPendingChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(HasPendingMailboxDelete));

    /// <summary>Opens the settings editor in a popup (the preview pane's Manage button).</summary>
    [RelayCommand]
    void ManageSettings()
    {
        if (Settings is not null)
            _openDialog?.Invoke(new DialogViewModel("Group Settings", Group.DisplayName, Settings) { Wide = true });
    }

    public string ManageText => Group.IsMailbox ? "Manage Access" : "Manage Owners and Members";

    public string ManageTip => Group.IsMailbox
        ? "Give or remove Full access, Send as and Send on behalf"
        : "Add or remove owners and members (changes go to Pending Changes first)";

    /// <summary>Opens the people editor in a popup (the preview pane's Manage button).</summary>
    [RelayCommand]
    void ManagePeople() => _openDialog?.Invoke(new DialogViewModel(Group.IsMailbox ? "Manage Access" : "Manage Owners and Members", Group.DisplayName, People));

    /// <summary>"Owned by Ada Lovelace and 1 other" for the preview, or why there's no owner.</summary>
    public string OwnersText
    {
        get
        {
            var owners = Group.OwnerList.Select(o => GroupAccess.Describe(o, _index).Name).ToArray();
            return owners.Length switch
            {
                0 => "No owners",
                1 => $"Owned by {owners[0]}",
                2 => $"Owned by {owners[0]} and {owners[1]}",
                _ => $"Owned by {owners[0]} and {owners.Length - 1:N0} others",
            };
        }
    }

    [RelayCommand]
    void OpenAccount()
    {
        if (Account is { } account)
            _openUser(account);
    }

    public string Email => Group.Mail ?? "No email address";
    public string Description => string.IsNullOrWhiteSpace(Group.Description) ? "No description" : Group.Description;
    public string Visibility => Group.Visibility ?? "Not set";
    public string CreatedText => Group.CreatedAt?.ToLocalTime().ToString("d MMM yyyy") ?? "Unknown";

    public IReadOnlyList<MemberRow> Members { get; private set; }

    /// <summary>The first few members, for the narrow preview pane.</summary>
    public IReadOnlyList<MemberRow> FirstMembers => Members.Take(PreviewMembers).ToArray();

    public bool HasMembers => Members.Count > 0;

    public string MoreMembersText => Members.Count > PreviewMembers ? $"and {Members.Count - PreviewMembers:N0} more" : "";

    /// <summary>"42 members: 40 users, 2 groups".</summary>
    public string MembersSummary
    {
        get
        {
            if (Members.Count == 0)
                return Group.IsMailbox ? "Nobody has been given access."
                    : Group.IsDynamic ? "No members match the rule yet."
                    : "No members.";
            if (Group.IsMailbox)
                return $"{Members.Count:N0} {(Members.Count == 1 ? "has" : "have")} access. Full access opens the mailbox; Send as and Send on behalf send from it.";
            var kinds = Members.GroupBy(m => m.TypeText).OrderByDescending(g => g.Count()).ToArray();
            // All of one kind: "27 direct members, all users", not "27 direct members: 27 users".
            if (kinds.Length == 1 && Members.Count > 1)
                return $"{Members.Count:N0} direct members, all {Plural(kinds[0].Key, Members.Count)}";
            var parts = kinds.Select(g => $"{g.Count():N0} {Plural(g.Key, g.Count())}");
            return $"{Members.Count:N0} direct {(Members.Count == 1 ? "member" : "members")}: {string.Join(", ", parts)}";
        }
    }

    [RelayCommand]
    void OpenMember(MemberRow member)
    {
        if (member.User is { } user)
            _openUser(user);
        else if (member.Group is { } group)
            _openGroup(group);
        else if (member.Contact is { } contact)
            _openContact?.Invoke(contact);
    }

    /// <summary>Whether this page matches Microsoft 365: checked when the page opens (see MainViewModel).</summary>
    public RecordFreshness Freshness { get; } = new();

    public bool Concerns(ChangeOp change) => PageSections.Names(change, Group.Id);

    /// <summary>Owners and members come from the local copy (re-read with the group); the mail and lifecycle settings are read live.</summary>
    public Task ReloadAsync(CancellationToken cancellationToken = default) =>
        Settings?.ReloadAsync()
        ?? Task.WhenAll(MailboxGeneral?.ReloadAsync(cancellationToken) ?? Task.CompletedTask, MailboxMail?.ReloadAsync(cancellationToken) ?? Task.CompletedTask);

    /// <summary>Shows the group as it is now (after changes are applied and read back).</summary>
    public void Update(GroupSummary group)
    {
        Group = group;
        Members = Rows(group);
        People.Update(group);
        Settings?.Update(group);
        if (Account is { } account)
        {
            MailboxGeneral?.RecordChanged(account);
            MailboxMail?.RecordChanged(account);
        }
        foreach (var name in new[]
                 {
                     nameof(Group), nameof(Title), nameof(Initials), nameof(TypeText), nameof(TypeKind), nameof(MembershipText), nameof(Account),
                     nameof(HasAccount), nameof(Email), nameof(Description), nameof(Visibility), nameof(Members), nameof(FirstMembers),
                     nameof(HasMembers), nameof(MoreMembersText), nameof(MembersSummary), nameof(OwnersText),
                 })
            OnPropertyChanged(name);
    }

    IReadOnlyList<MemberRow> Rows(GroupSummary group) => group.Members
        .Select(m => GroupAccess.Describe(m, _index) with { Access = m.Access })
        // People first, then nested groups, then devices, contacts and apps.
        .OrderBy(r => r.TypeText switch { "User" => 0, "Group" => 1, _ => 2 })
        .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
        .ToArray();

    static string Plural(string type, int count) => count == 1 ? type.ToLowerInvariant() : type.ToLowerInvariant() + "s";

    public void Dispose()
    {
        People.Dispose();
        Settings?.Dispose();
        MailboxGeneral?.Dispose();
        MailboxMail?.Dispose();
        if (_pipeline is not null)
            _pipeline.Changed -= OnPendingChanged;
    }
}
