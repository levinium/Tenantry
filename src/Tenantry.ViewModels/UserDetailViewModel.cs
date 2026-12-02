using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tenantry.Core.Capabilities;
using Tenantry.Core.Changes;
using Tenantry.Core.Directory;
using Tenantry.ViewModels.Lists;
using Tenantry.ViewModels.Records;

namespace Tenantry.ViewModels;

/// <summary>
/// A user's record, as a page (tabs across the top) or in the preview pane (a summary with one
/// Manage row per tab, opening that tab in a popup). Edits from any tab go to the Pending
/// changes tray and show here as pending until applied.
/// </summary>
public sealed partial class UserDetailViewModel : TabViewModel, IDisposable, IRefreshablePage
{
    readonly DateTimeOffset _now;
    readonly ChangePipeline? _pipeline;
    readonly Availability _canEdit;
    readonly IUserRecords? _records;
    readonly Action<DialogViewModel>? _openDialog;
    readonly Action? _closeDialog;
    readonly IDirectoryIndex _index;
    readonly Action<UserSummary> _openUser;
    readonly Action<GroupSummary> _openGroup;
    UserRow _row;

    /// <param name="openDialog">Shows a popup (the preview's Manage rows, Reset password); none in tests.</param>
    /// <param name="index">The local copy, for Groups &amp; access and the people pickers.</param>
    public UserDetailViewModel(UserSummary user, DateTimeOffset? now = null, ChangePipeline? pipeline = null, Availability? canEdit = null,
        IUserRecords? records = null, Action<DialogViewModel>? openDialog = null, Action? closeDialog = null,
        IDirectoryIndex? index = null, Action<UserSummary>? openUser = null, Action<GroupSummary>? openGroup = null,
        Workflows.IWorkflowLauncher? workflows = null)
    {
        _workflows = workflows;
        _now = now ?? DateTimeOffset.Now;
        _pipeline = pipeline;
        _canEdit = canEdit ?? Availability.No("Editing isn't available here");
        _records = records;
        _openDialog = openDialog;
        _closeDialog = closeDialog;
        _index = index ?? EmptyIndex.Instance;
        // Opening a record from a popup closes the popup first, so the page isn't hidden behind it.
        _openUser = u => { _closeDialog?.Invoke(); (openUser ?? (_ => { }))(u); };
        _openGroup = g => { _closeDialog?.Invoke(); (openGroup ?? (_ => { }))(g); };
        User = user;
        _row = new UserRow(user, _now);
        Sections = BuildSections();
        SelectedSection = Sections[0];
        MailTab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MailSection.IsReady))
            {
                OnPropertyChanged(nameof(Health));
                OnPropertyChanged(nameof(HasHealth));
            }
        };
        if (_pipeline is not null)
            _pipeline.Changed += OnPendingChanged;
    }

    public UserSummary User { get; private set; }

    public override string Title => User.DisplayName;

    public string Initials => _row.Initials;

    public string SecondaryText => _row.SecondaryText;

    public string StatusText => User.AccountEnabled ? "Sign-In Allowed" : "Sign-In Blocked";
    public BadgeKind StatusKind => _row.StatusKind;

    public string KindText => _row.KindText;
    public BadgeKind KindKind => _row.KindKind;

    public string Email => User.Mail ?? "No mailbox address";
    public string LastSignInText => _row.LastSignInText;
    public string LastSignInExact => _row.LastSignInExact;

    // Over 30 days ago the short form is already the date: show the date and time once, not the date twice.
    bool SignInTextIsDate => User.LastSignIn is null || LastSignInExact.StartsWith(LastSignInText, StringComparison.Ordinal);

    /// <summary>The Sign-In card's value: "3 days ago", or the date and time when that's all there is to say.</summary>
    public string LastSignInValue => User.LastSignIn is not null && SignInTextIsDate ? LastSignInExact : LastSignInText;

    /// <summary>The exact time under a relative value; null when the value already is it.</summary>
    public string? LastSignInCaption => SignInTextIsDate ? null : LastSignInExact;
    public string CreatedText => User.CreatedAt.ToLocalTime().ToString("d MMM yyyy");

    public IReadOnlyList<string> Licenses => User.Licenses;
    public bool HasLicenses => User.Licenses.Count > 0;

    public string MailboxText => User.Mailbox is { } m ? $"{m.Type} Mailbox" : "No Mailbox";

    public string ForwardingText => User.Mailbox?.Forwarding switch
    {
        ForwardingKind.External => $"Forwarding outside the organization, to {User.Mailbox.ForwardingTo}",
        ForwardingKind.Internal => $"Forwarding to {User.Mailbox.ForwardingTo}",
        _ => "Not Forwarding",
    };

    // ---- At a glance ----------------------------------------------------------------------

    /// <summary>What deserves attention, worst first; empty when all looks normal.</summary>
    public IReadOnlyList<HealthChip> Health
    {
        get
        {
            var chips = new List<HealthChip>();
            var isPerson = UserFields.TypeOf(User) is UserFields.Member or UserFields.Guest;
            // A blocked sign-in is already the status chip beside these.
            if (User.Mailbox?.Forwarding == ForwardingKind.External)
                chips.Add(new("Forwarding Outside", BadgeKind.Danger, $"Mail is forwarded to {User.Mailbox.ForwardingTo}, outside the organization."));
            if (isPerson && User.AccountEnabled)
            {
                if (User.LastSignIn is null)
                    chips.Add(new("Never Signed In", BadgeKind.Warning, "No sign-in recorded for this account."));
                else if (_now - User.LastSignIn > TimeSpan.FromDays(90))
                    chips.Add(new("Inactive 90+ Days", BadgeKind.Warning, $"Last signed in {Display.RelativeAfterVerb(User.LastSignIn, _now)}."));
            }
            // From Entra's MFA registration report (synced; absent without Entra ID P1).
            if (isPerson && User.AccountEnabled && User.Security is { MfaRegistered: false } security)
                chips.Add(security.IsAdmin
                    ? new("Admin Without MFA", BadgeKind.Danger, "Holds an admin role and has no multi-factor sign-in registered.")
                    : new("No MFA Registered", BadgeKind.Warning, "Signs in with a password alone. A Temporary Access Pass (Security & Sign-In) lets them set MFA up."));            if (User.Kind == UserKind.Member && isPerson && User.Licenses.Count == 0)
                chips.Add(new("Unlicensed", BadgeKind.Warning, "A member account with no licenses: no mailbox, Office apps or OneDrive."));
            if (!isPerson && User.Licenses.Count > 0)
                chips.Add(new("Licensed Mailbox Account", BadgeKind.Info, "Shared, room and equipment mailboxes usually need no license (up to 50 GB)."));
            if (User.SyncedFromOnPremises)
                chips.Add(new("Synced from On-Premises AD", BadgeKind.Info, UserSummary.SyncedReason));
            if (User.Mailbox?.LitigationHold == true)
                chips.Add(new("Litigation Hold", BadgeKind.Info, "Mailbox content is preserved, even if deleted."));
            // From the mailbox itself, once the Mail tab has read it.
            if (MailTab.IsReady && MailTab.IsNearlyFull)
                chips.Add(new("Mailbox Nearly Full", BadgeKind.Warning, $"{MailTab.UsedText}. Mail stops arriving when it's full."));
            if (MailTab.IsReady && MailTab.IsAutoReplying)
                chips.Add(new("Automatic Reply On", BadgeKind.Info, MailTab.AutoReplyText));
            return chips;
        }
    }

    public bool HasHealth => Health.Count > 0;

    // ---- Tabs -----------------------------------------------------------------------------

    /// <summary>Overview first, then one tab per area. The preview shows all but Overview as Manage rows.</summary>
    public IReadOnlyList<RecordSection> Sections { get; private set; }

    public AccountSection Account => Sections.OfType<AccountSection>().Single();

    public LicensesSection LicensesTab => Sections.OfType<LicensesSection>().Single();

    public GroupsAccessSection GroupsTab => Sections.OfType<GroupsAccessSection>().Single();

    public MailSection MailTab => Sections.OfType<MailSection>().Single();

    /// <summary>A record page reads the mailbox straight away, so its health chips (nearly full, auto-reply) show on Overview.</summary>
    public void LoadMailInBackground() => _ = MailTab.LoadAsync();

    public IReadOnlyList<RecordSection> ManageRows => Sections.Skip(1).ToArray();

    [ObservableProperty]
    public partial RecordSection? SelectedSection { get; set; }

    partial void OnSelectedSectionChanged(RecordSection? value) => _ = value?.LoadAsync();

    IReadOnlyList<RecordSection> BuildSections() =>
    [
        new OverviewSection(this),
        new AccountSection(User, _records, _pipeline, _canEdit, _index),
        new LicensesSection(User, _records, _pipeline, _canEdit),
        new GroupsAccessSection(User, _index, _pipeline, _canEdit, _records, _openGroup, _openUser),
        new MailSection(User, _records, _pipeline, _canEdit, _index, OpenConvertMailbox),
        new OneDriveSection(User, _records as IOneDriveRecords, _pipeline, _canEdit, _index, _workflows),
        new SecuritySection(User, _records as ISecurityRecords, _pipeline, _canEdit, _openDialog, _closeDialog),
        new DevicesSection(User, _records as IDeviceRecords, _pipeline, _canEdit, _records as IAppActivationRecords),
        new ActivitySection(User, _records as IActivityRecords, _pipeline),
    ];

    /// <summary>Opens a tab's editor in a popup (the preview pane's Manage buttons).</summary>
    [RelayCommand]
    void Manage(RecordSection section)
    {
        _ = section.LoadAsync();
        // Mail says how its changes are staged at the top of every page; Activity changes nothing.
        var footnote = section is MailSection or ActivitySection ? null : DialogViewModel.Staged;
        _openDialog?.Invoke(new DialogViewModel(section.Title, User.DisplayName, section, footnote)
        {
            Wide = true,
            Tall = section is MailSection or SecuritySection,
        });
    }

    // ---- Quick actions --------------------------------------------------------------------

    public bool CanEdit => _pipeline is not null && _canEdit.IsAvailable;

    public string EditReason => _pipeline is null ? "This tenant can't be edited" : _canEdit.Reason ?? "";

    ChangeTarget Target => new("user", User.Id, User.DisplayName, User.UserPrincipalName);

    SetSignInAllowed? PendingSignIn => _pipeline?.PendingFor(User.Id, "signin") as SetSignInAllowed;

    public bool HasPendingSignIn => PendingSignIn is not null;

    public string PendingSignInText => PendingSignIn is { } p ? $"Pending: sign-in will be {(p.New ? "allowed" : "blocked")}" : "";

    /// <summary>"Block sign-in" / "Allow sign-in", or "Undo" when a change is already staged.</summary>
    public string SignInActionText => HasPendingSignIn ? "Undo Sign-In Change" : User.AccountEnabled ? "Block Sign-In" : "Allow Sign-In";

    /// <summary>The button blocks sign-in (filled red); allowing it again or undoing is a plain button.</summary>
    public bool IsBlockAction => !HasPendingSignIn && User.AccountEnabled;

    public string SignInActionTip => !CanEdit ? EditReason
        : HasPendingSignIn ? "Take the sign-in change out of Pending Changes"
        : User.AccountEnabled ? "Stop this account signing in (added to Pending Changes)"
        : "Let this account sign in again (added to Pending Changes)";

    [RelayCommand]
    void ToggleSignIn()
    {
        if (!CanEdit)
            return;
        if (PendingSignIn is { } pending)
            _pipeline!.Unstage(pending);
        else
            _pipeline!.Stage(new SetSignInAllowed(Target, User.AccountEnabled, !User.AccountEnabled));
    }

    /// <summary>A guest's password belongs to their own organization; Graph refuses to set it.</summary>
    public bool CanResetPassword => CanEdit && User.Kind != UserKind.Guest;

    public string ResetPasswordTip => !CanEdit ? EditReason
        : User.Kind == UserKind.Guest ? "Guests sign in with their own organization's account, so their password is changed there."
        : "Give them a new temporary password (shown to you once)";

    [RelayCommand]
    void ResetPassword()
    {
        if (CanResetPassword)
            _openDialog?.Invoke(new DialogViewModel("Reset Password", User.DisplayName,
                new ResetPasswordViewModel(Target, _pipeline!, () => _closeDialog?.Invoke())));
    }

    public bool HasMailbox => User.Mailbox is not null;

    public string ConvertMailboxText => User.Mailbox?.Type == "Shared" ? "Convert to a User Mailbox…" : "Convert to a Shared Mailbox…";

    /// <summary>Opens the Convert mailbox popup (the Actions menu and the Mail tab).</summary>
    [RelayCommand]
    void OpenConvertMailbox()
    {
        if (CanEdit && User.Mailbox is not null)
            _openDialog?.Invoke(new DialogViewModel("Convert Mailbox", User.DisplayName,
                new ConvertMailboxViewModel(User, _records, _pipeline!, () => _closeDialog?.Invoke())));
    }

    readonly Workflows.IWorkflowLauncher? _workflows;

    /// <summary>The workflows (Offboard, Respond to a compromise) are in the Actions menu.</summary>
    public bool CanOffboard => CanEdit && _workflows is not null;

    /// <summary>Opens the offboarding checklist for this person.</summary>
    [RelayCommand]
    void Offboard()
    {
        if (CanOffboard)
            _workflows!.Offboard([User]);
    }

    /// <summary>Opens the compromised-account response for this person.</summary>
    [RelayCommand]
    void RespondToCompromise()
    {
        if (CanOffboard)
            _workflows!.RespondToCompromise([User]);
    }

    public bool HasPendingSignOut => _pipeline?.PendingFor(User.Id, "sessions") is not null;

    public string SignOutText => HasPendingSignOut ? "Undo Sign Out Everywhere" : "Sign Out Everywhere";

    [RelayCommand]
    void SignOutEverywhere()
    {
        if (!CanEdit)
            return;
        if (_pipeline!.PendingFor(User.Id, "sessions") is { } pending)
            _pipeline.Unstage(pending);
        else
            _pipeline.Stage(new RevokeSessions(Target));
    }

    void OnPendingChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(HasPendingSignIn));
        OnPropertyChanged(nameof(PendingSignInText));
        OnPropertyChanged(nameof(SignInActionText));
        OnPropertyChanged(nameof(IsBlockAction));
        OnPropertyChanged(nameof(SignInActionTip));
        OnPropertyChanged(nameof(HasPendingSignOut));
        OnPropertyChanged(nameof(SignOutText));
    }

    /// <summary>Whether this page matches Microsoft 365: checked when the page opens (see MainViewModel).</summary>
    public RecordFreshness Freshness { get; } = new();

    public bool Concerns(Tenantry.Core.Changes.ChangeOp change) => PageSections.Names(change, User.Id);

    public Task ReloadAsync(CancellationToken cancellationToken = default) => PageSections.ReloadAsync(Sections, cancellationToken);

    /// <summary>Shows the user as they are now (after changes are applied and read back).</summary>
    public void Update(UserSummary user)
    {
        User = user;
        _row = new UserRow(user, _now);
        // The tabs stay (rebuilding them would jump back to Overview); each re-reads if it needs to.
        foreach (var section in Sections)
            section.RecordChanged(user);
        foreach (var name in new[]
                 {
                     nameof(User), nameof(Title), nameof(Initials), nameof(SecondaryText), nameof(StatusText), nameof(StatusKind),
                     nameof(KindText), nameof(KindKind), nameof(Email), nameof(LastSignInText), nameof(LastSignInExact), nameof(LastSignInValue), nameof(LastSignInCaption), nameof(CreatedText),
                     nameof(Licenses), nameof(HasLicenses), nameof(MailboxText), nameof(ForwardingText), nameof(Health), nameof(HasHealth),
                     nameof(SignInActionText), nameof(IsBlockAction), nameof(SignInActionTip), nameof(PendingSignInText), nameof(HasPendingSignIn),
                     nameof(CanResetPassword), nameof(ResetPasswordTip),
                 })
            OnPropertyChanged(name);
    }

    void DisposeSections()
    {
        foreach (var section in Sections.OfType<IDisposable>())
            section.Dispose();
    }

    public void Dispose()
    {
        DisposeSections();
        if (_pipeline is not null)
            _pipeline.Changed -= OnPendingChanged;
    }
}
