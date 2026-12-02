using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tenantry.Core.Capabilities;
using Tenantry.Core.Directory;
using Tenantry.Core.Tenancy;
using Tenantry.ViewModels.Editing;
using Tenantry.ViewModels.Lists;

namespace Tenantry.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable, ISyncStatus, Workflows.IWorkflowLauncher, ITabHost
{
    const string Later = "Coming in a later release";

    /// <summary>How often an open tenant checks for changes.</summary>
    public static readonly TimeSpan DefaultSyncInterval = TimeSpan.FromMinutes(10);

    readonly ConnectedTenant _tenant;
    readonly Action _switchTenant;
    readonly Func<DateTimeOffset> _now;
    readonly TimeSpan? _syncInterval;
    readonly CancellationTokenSource _lifetime = new();
    readonly DirectoryIndex _index = new();

    /// <param name="syncInterval">How often to check for changes while open; null checks only on open and on Refresh.</param>
    /// <param name="preferences">App-wide choices such as whether the preview pane is open; kept in memory when null.</param>
    public MainViewModel(ConnectedTenant tenant, Action? switchTenant = null, Func<DateTimeOffset>? now = null, TimeSpan? syncInterval = null,
        IAppPreferencesStore? preferences = null)
    {
        _tenant = tenant;
        _switchTenant = switchTenant ?? (() => { });
        _now = now ?? (() => DateTimeOffset.Now);
        _syncInterval = syncInterval;
        LastSyncedAt = tenant.Sync?.LastSyncedAt;
        MissingPermissions = tenant.MissingPermissions ?? [];
        if (tenant.Sync is not null)
            Freshness.BringUpToDate = BringUpToDateAsync;

        var createUsers = Evaluate(Capabilities.EditUsers);
        Users = DataListViewModel.Create(UserList.Definition(_now, u => NewUserPage(u)), LoadUsersAsync, OpenUser, tenant.ListState, _now);
        Users.PrimaryAction = tenant.Changes is { } creating && createUsers.IsAvailable
            ? new ListPrimaryAction("New User", "PersonAdd", true, "Add someone: name, sign-in, password, licenses, groups and manager", () =>
                ShowDialog(new Records.DialogViewModel("New User", TenantName,
                    new Records.NewUserViewModel(creating, _tenant.Records as IUserRecords, _index, CloseDialog))))
            : new ListPrimaryAction("New User", "PersonAdd", false, createUsers.Reason ?? "This tenant can't be edited");
        Users.SecondaryAction = tenant.Changes is { } importing && createUsers.IsAvailable
            ? new ListPrimaryAction("Import from CSV", "DocumentTable", true, "Create or update many people from a spreadsheet, using Tenantry's template", () =>
                ShowDialog(new Records.DialogViewModel("Import Users from CSV", TenantName,
                    new Records.ImportUsersViewModel(importing, _tenant.Records as IUserRecords, _index, CloseDialog))))
            : null;
        Groups = DataListViewModel.Create(GroupList.Definition(g => NewGroupPage(g)), LoadGroupsAsync, OpenGroup, tenant.ListState, _now);
        Groups.PrimaryAction = tenant.Changes is { } grouping && createUsers.IsAvailable
            ? new ListPrimaryAction("New Group", "PeopleAdd", true, "Make a Microsoft 365 group, security group, distribution list or shared mailbox", () =>
                ShowDialog(new Records.DialogViewModel("New Group", TenantName,
                    new Records.NewGroupViewModel(grouping, _tenant.Records as IUserRecords, _index, CloseDialog))))
            : new ListPrimaryAction("New Group", "PeopleAdd", false, createUsers.Reason ?? "This tenant can't be edited");
        Groups.SecondaryAction = tenant.Changes is { } restoring && tenant.Records is IGroupRecords groupRecords && createUsers.IsAvailable
            ? new ListPrimaryAction("Deleted Groups", "ArrowUndo", true, "Microsoft 365 and security groups deleted in the last 30 days, to restore", () =>
                ShowDialog(new Records.DialogViewModel("Deleted Groups", TenantName, new Records.DeletedGroupsViewModel(groupRecords, restoring, _now))
                    { Wide = true }))
            : null;
        Contacts = DataListViewModel.Create(ContactList.Definition(c => NewContactPage(c, preview: true)), LoadContactsAsync, OpenContact, tenant.ListState, _now);
        Contacts.EmptyText = "No contacts. A contact is an outside address in the address list, so it can go on distribution lists.";
        Contacts.PrimaryAction = tenant.Changes is not null && createUsers.IsAvailable
            ? new ListPrimaryAction("New Contact", "PersonAdd", true, "Add an outside address to the address list, so it can go on lists", () => NewContact(null, null))
            : new ListPrimaryAction("New Contact", "PersonAdd", false, createUsers.Reason ?? "This tenant can't be edited");
        Contacts.SelectionPanel = (rows, uncheck) =>
            Records.SelectionPanelViewModel.ForContacts(rows, uncheck, _index, _tenant.Changes, Evaluate(Capabilities.EditUsers));
        var manageDevices = Evaluate(Capabilities.ManageDevices);
        Devices = DataListViewModel.Create(DeviceList.Definition(d => new Records.DevicePreviewViewModel(d, _tenant.Changes, manageDevices, _now, _index, OpenUser)),
            LoadDevicesAsync, OpenDevice, tenant.ListState, _now);
        Devices.PrimaryAction = HasSync ? new ListPrimaryAction("Refresh Devices", "ArrowSync", true,
            "Read devices from Entra and Intune again now (they're otherwise checked with everything else)", () => _ = RefreshDevicesAsync()) : null;
        Devices.SelectionPanel = (rows, uncheck) =>
            Records.SelectionPanelViewModel.ForDevices(rows, uncheck, _tenant.Changes, manageDevices, _now);
        DevicesArea = new DevicesAreaViewModel(Devices, tenant.Records as IAutopilotRecords, tenant.Changes, manageDevices, tenant.ListState, _now,
            managedId => { if (_devices.FirstOrDefault(d => d.ManagedId == managedId) is { } device) OpenDevice(device); }, tenant.Records as IIntunePolicyRecords, _index);
        // SharePoint: one local copy of every site collection, shown as Sites and as OneDrives.
        _manageSites = Evaluate(Capabilities.ManageSites);
        object SitePreview(SiteSummary s) => new Records.SitePreviewViewModel(s, _index, OpenUser, OpenGroup,
            tenant.Changes is { } siteChanges && _manageSites.IsAvailable
                ? new Editing.BulkEditorViewModel(s.Title, Records.BulkActions.ForSites(() => [s], index: _index, me: tenant.Account, tenantSharing: OrganizationSharing), siteChanges)
                : null,
            tenant.Changes is null ? "This tenant can't be edited" : _manageSites.Reason);
        var sites = DataListViewModel.Create(SiteList.Sites(SitePreview), async ct => (await LoadSitesAsync(ct)).Where(s => s.Kind != SiteKind.OneDrive).ToArray(),
            row => OpenSite((SiteSummary)row), tenant.ListState, _now);
        var oneDrives = DataListViewModel.Create(SiteList.OneDrives(SitePreview), async ct => (await LoadSitesAsync(ct)).Where(s => s.Kind == SiteKind.OneDrive).ToArray(),
            row => OpenSite((SiteSummary)row), tenant.ListState, _now);
        foreach (var list in new[] { sites, oneDrives })
        {
            list.PrimaryAction = HasSync ? new ListPrimaryAction("Refresh Sites", "ArrowSync", true,
                "Read sites and OneDrives from SharePoint again now (they're otherwise read hourly)", () => _ = RefreshSitesAsync()) : null;
            list.SelectionPanel = (rows, uncheck) =>
                Records.SelectionPanelViewModel.ForSites(rows, uncheck, _tenant.Changes, _manageSites, _index, _tenant.Account, OrganizationSharing);
        }
        sites.SecondaryAction = sites.PrimaryAction;
        sites.PrimaryAction = tenant.Changes is { } siteMaking && _manageSites.IsAvailable
            ? new ListPrimaryAction("New Site", "GlobeAdd", true, "Make a team site (with a Microsoft 365 group) or a communication site", () =>
                ShowDialog(new Records.DialogViewModel("New Site", TenantName,
                    new Records.NewSiteViewModel(siteMaking, _index, SharePointRoot(), _sites, _tenant.Account, CloseDialog,
                        SharePoint!.Deleted.Rows.OfType<DeletedSite>().Select(d => d.Url).ToArray()))))
            : new ListPrimaryAction("New Site", "GlobeAdd", false, tenant.Changes is null ? "This tenant can't be edited" : _manageSites.Reason ?? "");
        SharePoint = new SharePointAreaViewModel(sites, oneDrives, tenant.Records as IDeletedSiteRecords, tenant.Changes, _manageSites, tenant.ListState, _now,
            tenant.Records is IFileSearchRecords files
                ? new FindFilesViewModel(files, () => _sites, _index, tenant.Changes, _manageSites, tenant.Account, tenant.ListState, _now)
                : null);
        // Security & Compliance: admin roles (8a), read live.
        _manageRoles = Evaluate(Capabilities.ManageRoles);
        SecurityArea = new SecurityAreaViewModel(tenant.Records as IRoleRecords, tenant.Changes, tenant.ListState, _now, OpenRole,
            tenant.Changes is not null && _manageRoles.IsAvailable && tenant.Records is IRoleRecords ? () => EditRole(null) : null,
            tenant.Changes is null ? "This tenant can't be edited" : _manageRoles.Reason, tenant.Account, _index,
            tenant.Records as IConditionalAccessRecords, OpenCaPolicy,
            tenant.Changes is not null && Evaluate(Capabilities.ManageConditionalAccess).IsAvailable ? () => OpenCaEditor(null) : null,
            tenant.Changes is null ? "This tenant can't be edited" : Evaluate(Capabilities.ManageConditionalAccess).Reason,
            tenant.Records as IAppRecords, OpenAppRegistration, OpenEnterpriseApp,
            tenant.Changes is not null && Evaluate(Capabilities.ManageApps).IsAvailable && tenant.Records is IAppRecords ? NewApp : null,
            tenant.Changes is null ? "This tenant can't be edited" : Evaluate(Capabilities.ManageApps).Reason,
            tenant.Records as IAuthMethodRecords, tenant.Changes is not null && Evaluate(Capabilities.ManageAuthPolicy).IsAvailable,
            tenant.Changes is null ? "This tenant can't be edited" : Evaluate(Capabilities.ManageAuthPolicy).Reason,
            tenant.Records as IRiskRecords, Evaluate(Capabilities.ManageRisk),
            id => { if (_index.User(id) is { } person) OpenUser(person); },
            async id => { if ((await SecurityArea!.AppsAsync())?.EnterpriseApps.FirstOrDefault(e => e.Id == id) is { } app) OpenEnterpriseApp(app); },
            tenant.Records as IAuditRecords, tenant.Records as IEDiscoveryRecords, OpenCase, OpenSearch,
            EdEditable ? NewCase : null, EdEditable ? () => EdContextFor().NewSearch(null) : null,
            tenant.Changes is null ? "This tenant can't be edited" : Evaluate(Capabilities.ManageEDiscovery).Reason,
            tenant.Records as IRetentionRecords, tenant.Records is IRetentionRecords ? RetentionContextFor() : null, OpenScope,
            tenant.Changes is null ? "This tenant can't be edited" : Evaluate(Capabilities.ManageRetention).Reason,
            tenant.Records as IPurviewObjectRecords, Evaluate(Capabilities.ManageProtection));
        SecurityArea.RolesRead += (_, _) => FollowRoles();
        SecurityArea.PoliciesRead += (_, _) => FollowPolicies();
        SecurityArea.AppsRead += (_, _) => FollowApps();
        SecurityArea.EDiscoveryRead += (_, _) => FollowEDiscovery();
        SecurityArea.RetentionRead += (_, _) => FollowRetention();
        var shared = new SharedListPreferences(preferences ?? new MemoryAppPreferencesStore());
        Users.FollowSharedPreferences(shared);
        Groups.FollowSharedPreferences(shared);
        Contacts.FollowSharedPreferences(shared);
        Devices.FollowSharedPreferences(shared);
        DevicesArea.Autopilot.FollowSharedPreferences(shared);
        SharePoint.Sites.FollowSharedPreferences(shared);
        SharePoint.OneDrives.FollowSharedPreferences(shared);
        SharePoint.Deleted.FollowSharedPreferences(shared);
        SecurityArea.Roles.FollowSharedPreferences(shared);
        SecurityArea.Policies.FollowSharedPreferences(shared);
        SecurityArea.Registrations.FollowSharedPreferences(shared);
        SecurityArea.EnterpriseApps.FollowSharedPreferences(shared);
        SecurityArea.RiskyUsers.FollowSharedPreferences(shared);
        SecurityArea.RiskDetections.FollowSharedPreferences(shared);
        SecurityArea.RiskyApps.FollowSharedPreferences(shared);
        SecurityArea.AuditLog.Results.FollowSharedPreferences(shared);
        SecurityArea.Cases.FollowSharedPreferences(shared);
        SecurityArea.Searches.FollowSharedPreferences(shared);
        SecurityArea.RetentionPolicies.FollowSharedPreferences(shared);
        SecurityArea.RetentionLabels.FollowSharedPreferences(shared);
        SecurityArea.AdaptiveScopes.FollowSharedPreferences(shared);
        if (tenant.Changes is { } changes)
        {
            Pending = new PendingChangesViewModel(changes, tenant.TenantName, showTestMode: !tenant.IsDemo, AfterChangesAppliedAsync,
                tenant.Scripts is null ? null : ShowPowerShell, change => StaleCheck.Reason(change, _index));
        }
        // Several rows checked: the preview pane becomes a selection panel with bulk changes.
        var canEditMany = Evaluate(Capabilities.EditUsers);
        Users.SelectionPanel = (rows, uncheck) =>
            Records.SelectionPanelViewModel.ForUsers(rows, uncheck, _index, _tenant.Records, _tenant.Changes, canEditMany, this);
        Groups.SelectionPanel = (rows, uncheck) =>
            Records.SelectionPanelViewModel.ForGroups(rows, uncheck, _index, _tenant.Changes, canEditMany);

        var readUsers = Evaluate(Capabilities.ReadUsers);
        var mailSecurity = Evaluate(Capabilities.ManageMailSecurity);
        if (tenant.Records is IMailSecurity mail)
        {
            MailSecurity = new MailSecurity.MailSecurityViewModel(mail, tenant.Changes, mailSecurity, tenant.ListState, _now, this, tenant.Account,
                address => (_index.UserByUpn(address) ?? _index.AllUsers.FirstOrDefault(u => string.Equals(u.Mailbox?.PrimaryAddress, address, StringComparison.OrdinalIgnoreCase)))
                    is { } person ? () => OpenUser(person) : null);
            // The preview pane is one choice for every list, remembered between runs.
            foreach (var list in MailSecurity.Lists)
                list.FollowSharedPreferences(shared);
        }
        // Reports (9): health checks over the lists' own views, and the change log.
        Reports = new ReportsAreaViewModel(
        [
            new("People", Users, "inactive", "signed in to nothing for 90 days or more, yet still able to sign in"),
            new("People", Users, "licensed-blocked", "can't sign in but still hold a license someone pays for"),
            new("People", Users, "unlicensed", "members who can sign in but have no license", Concern: false),
            new("People", Users, "guests-never", "invited from outside but never signed in"),
            new("Sign-In Security", Users, "admins-no-mfa", "admins with no second sign-in step registered"),
            new("Sign-In Security", Users, "no-mfa", "people with no second sign-in step registered"),
            new("Sign-In Security", Users, "admins", "everyone with an admin role", Concern: false),
            new("Mail", Users, "forwarding-external", "mail sent on automatically to outside addresses"),
            new("Mail", Users, "nearly-full", "mailboxes close to their storage limit"),
            new("Mail", Users, "pop-imap", "older mail apps that skip modern sign-in protections"),
            new("Mail", Users, "licensed-shared", "shared mailboxes holding a license they may not need", Concern: false),
            new("Groups", Groups, "empty", "groups with no members"),
            new("Groups", Groups, "nobody", "shared mailboxes nobody has access to"),
            new("Groups", Groups, "public", "groups anyone in the organization can join and read", Concern: false),
            new("Devices", Devices, "not-compliant", "devices that fail their compliance policies"),
            new("Devices", Devices, "not-encrypted", "devices whose disks aren't encrypted"),
            new("Devices", Devices, "stale", "devices not seen for 90 days or more"),
            new("Devices", Devices, "not-managed", "devices Intune doesn't manage", Concern: false),
            new("SharePoint & OneDrive", SharePoint.Sites, "external", "sites shared outside the organization", Concern: false),
            new("SharePoint & OneDrive", SharePoint.Sites, "nearly-full", "sites close to their storage limit"),
            new("SharePoint & OneDrive", SharePoint.Sites, "inactive", "sites with no activity for 180 days or more", Concern: false),
            new("SharePoint & OneDrive", SharePoint.OneDrives, "nearly-full", "OneDrives close to their storage limit"),
        ], tenant.Changes, ShowView, target =>
        {
            if (target.Kind == "user" && _index.User(target.Id) is { } person)
                OpenUser(person);
            else if (target.Kind == "group" && _index.Group(target.Id) is { } group)
                OpenGroup(group);
        }, tenant.ListState, _now,
            tenant.Resources as Tenantry.Core.Cache.ILogArchive ?? tenant.Records as Tenantry.Core.Cache.ILogArchive,
            tenant.Sync is { } logSync ? () => logSync.ArchiveLogsNowAsync(null, CancellationToken.None) : null,
            id => { if (_index.User(id) is { } person) OpenUser(person); },
            tenant.Scripts, tenant.Scripts is null ? null : change => ShowPowerShell([change]),
            tenant.PowerShell is null ? null : OpenConsole,
            tenant.Sync is { } noting ? () => noting.LogNotes : null);
        if (tenant.Sync is { } archiving)
        {
            // The archive runs on a worker thread; its pages re-read back on this (the UI) thread.
            var uiContext = SynchronizationContext.Current;
            archiving.LogsArchived += (_, _) =>
            {
                if (uiContext is null)
                    Reports.Archived();
                else
                    uiContext.Post(_ => Reports.Archived(), null);
            };
        }
        // Health (15a): service health and Message Center, read live when first shown.
        Health = new HealthAreaViewModel(tenant.Records as IServiceHealthRecords, tenant.ListState, _now);
        foreach (var list in Health.Lists)
            list.FollowSharedPreferences(shared);
        // Organization (15b-15f): the admin centers' settings, read live when first shown.
        Organization = new OrganizationAreaViewModel(tenant.ListState, _now, tenant.Records as IOrgObjectRecords, tenant.Changes,
            tenant.Changes is null ? Availability.No("This tenant can't be edited") : Evaluate(Capabilities.ManageOrganization), tenant.Records as IUsageReportRecords);
        // Apps: the app lists (kept by the Security area) and Organization's App Consent, on their own pages.
        AppsArea = new AppsAreaViewModel(SecurityArea, Organization.OrgPages.GetValueOrDefault("consent"));
        Reports.ChangeLog.FollowSharedPreferences(shared);
        Reports.SignIns.List.FollowSharedPreferences(shared);
        Reports.Audits.List.FollowSharedPreferences(shared);
        Reports.ExchangeAdmin.List.FollowSharedPreferences(shared);
        Sections =
        [
            new NavSection("users", "Users", readUsers.Reason),
            new NavSection("contacts", "Contacts", readUsers.Reason),
            new NavSection("groups", GroupList.AreaTitle, readUsers.Reason),
            new NavSection("mail", "Mail & Security", MailSecurity is null ? "Mail & Security needs Exchange Online" : mailSecurity.Reason),
            new NavSection("sharepoint", "SharePoint & OneDrive", readUsers.Reason),
            new NavSection("devices", "Devices", readUsers.Reason),
            new NavSection("apps", "Apps", readUsers.Reason),
            new NavSection("security", "Security & Compliance", readUsers.Reason),
            new NavSection("health", "Health", readUsers.Reason),
            new NavSection("organization", "Organization", readUsers.Reason),
            new NavSection("reports", "Reports", readUsers.Reason),
        ];
        Tabs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRecordTabs));
        CheckPreviewsWhenTheySettle();
        RefreshPagesAfterChanges();
        SelectedSection = Sections[0];
    }

    public string TenantName => _tenant.TenantName;

    public string Account => _tenant.Account;

    public string TenantInitials => Display.Initials(_tenant.TenantName);

    public bool IsDemo => _tenant.IsDemo;

    public string WindowTitle => $"Tenantry · {TenantName}";

    public IReadOnlyList<NavSection> Sections { get; }

    public ObservableCollection<TabViewModel> Tabs { get; } = [];

    public DataListViewModel Users { get; }

    public DataListViewModel Groups { get; }

    /// <summary>Mail contacts: outside addresses in the address list (its own sidebar entry, below Users).</summary>
    public DataListViewModel Contacts { get; }

    public DataListViewModel Devices { get; }

    /// <summary>The Devices area's tab: the device list and Autopilot, as pages.</summary>
    public DevicesAreaViewModel DevicesArea { get; }

    /// <summary>Reports and the change log.</summary>
    public ReportsAreaViewModel Reports { get; }

    /// <summary>The Organization area: service health, Message Center and the admin center's settings.</summary>
    public HealthAreaViewModel Health { get; }

    public OrganizationAreaViewModel Organization { get; }

    /// <summary>The SharePoint &amp; OneDrive area's tab: Sites and OneDrives, as pages.</summary>
    public SharePointAreaViewModel SharePoint { get; }

    IReadOnlyList<SiteSummary> _sites = [];

    readonly Availability _manageSites;

    /// <summary>The organization's sharing level, for the sharing choices (read once, when first needed).</summary>
    Task<int> OrganizationSharing(CancellationToken cancellationToken) =>
        _tenant.Records is ISiteRecords records ? records.GetOrganizationSharingAsync(cancellationToken) : Task.FromResult(2);

    /// <summary>The tenant's SharePoint address, from its root site (or any site) in the local copy.</summary>
    string SharePointRoot()
    {
        var site = _sites.FirstOrDefault(s => s.IsRoot) ?? _sites.FirstOrDefault(s => s.Kind != SiteKind.OneDrive);
        return site is null ? "" : new Uri(site.Url).GetLeftPart(UriPartial.Authority);
    }

    /// <summary>Opens a site's or OneDrive's page, or switches to it if it is already open.</summary>
    public void OpenSite(SiteSummary site) =>
        OpenTab(t => t is SiteDetailViewModel p && p.Site.Id == site.Id,
            () => new SiteDetailViewModel(site, _tenant.Records as ISiteRecords, _index, OpenUser, OpenGroup,
                _tenant.Changes, _manageSites, _tenant.Account, OrganizationSharing));

    async Task<IReadOnlyList<SiteSummary>> LoadSitesAsync(CancellationToken cancellationToken) =>
        _sites = await _tenant.Directory.GetSitesAsync(cancellationToken);

    /// <summary>The Sites lists' Refresh: sites and OneDrives from SharePoint now, then both lists.</summary>
    async Task RefreshSitesAsync()
    {
        if (IsSyncing)
            return;
        var lists = new[] { SharePoint.Sites, SharePoint.OneDrives };
        foreach (var list in lists)
            list.ShowLoading("Reading sites and OneDrives from SharePoint…");
        try
        {
            var failed = await SyncAsync(null, SyncScope.Refresh, _lifetime.Token, sitesOnly: true) is null;
            foreach (var list in lists)
                await list.ReloadAsync(_lifetime.Token);
            // After the reloads, which clear the error line when the local copy reads fine.
            if (failed)
                foreach (var list in lists)
                    list.ShowLoadError($"Couldn't read sites: {SyncError}");
        }
        catch (OperationCanceledException)
        {
            // The tenant was closed.
        }
        finally
        {
            foreach (var list in lists)
                list.ShowLoading(null);
        }
    }

    /// <summary>The Security &amp; Compliance area's tab: Admin Roles (8a), as pages.</summary>
    public SecurityAreaViewModel SecurityArea { get; }

    /// <summary>App registrations, enterprise apps, deleted apps, app consent and risky apps.</summary>
    public AppsAreaViewModel AppsArea { get; }

    readonly Availability _manageRoles;

    static readonly RoleDirectory NoRoles = new([], [], null);

    /// <summary>Opens a role's page, or switches to it if it is already open.</summary>
    public void OpenRole(RoleSummary role) =>
        OpenTab(t => t is RoleDetailViewModel p && p.Role.Role.Id == role.Role.Id,
            () => new RoleDetailViewModel(role, SecurityArea.Directory ?? NoRoles, _tenant.Changes, _manageRoles, _index, OpenUser, OpenGroup,
                _tenant.Changes is not null && _manageRoles.IsAvailable ? r => EditRole(r) : null, _tenant.Records as IRoleRecords) { Me = _tenant.Account });

    /// <summary>Opens the custom-role editor: a new role, or one to change.</summary>
    void EditRole(AdminRole? role)
    {
        if (_tenant.Changes is not { } changes || _tenant.Records is not IRoleRecords records)
            return;
        ShowDialog(new Records.DialogViewModel(role is null ? "New Custom Role" : $"Edit {role.Name}", TenantName,
            new Records.CustomRoleEditorViewModel(changes, records, [.. (SecurityArea.Directory ?? NoRoles).Roles.Select(r => r.Role)], role, CloseDialog)));
    }

    /// <summary>Opens a Conditional Access policy's page, or switches to it if it is already open.</summary>
    public void OpenCaPolicy(CaPolicyRow row) =>
        OpenTab(t => t is CaPolicyDetailViewModel p && p.Policy.Id == row.Policy.Id,
            () => new CaPolicyDetailViewModel(row, _tenant.Changes, Evaluate(Capabilities.ManageConditionalAccess), p => OpenCaEditor(p)));

    static readonly CaDirectory NoPolicies = new([], CaNames.Empty, []);

    /// <summary>Opens the policy editor: a new policy, or one to change (its editor tab, if already open).</summary>
    public void OpenCaEditor(CaPolicy? policy)
    {
        if (_tenant.Changes is not { } changes)
            return;
        OpenTab(t => policy is not null && t is CaPolicyEditorViewModel e && e.EditingId == policy.Id,
            () => new CaPolicyEditorViewModel(policy, SecurityArea.CaDirectory ?? NoPolicies, changes, _tenant.Records as ICaEditingRecords,
                _tenant.Records as IRoleRecords, _index, _tenant.Account, CloseTab, _tenant.Context.RoleTemplateIds));
    }

    /// <summary>Open policy pages show the policies as just read.</summary>
    void FollowPolicies()
    {
        if (SecurityArea.CaDirectory is not { } directory)
            return;
        foreach (var page in Tabs.OfType<CaPolicyDetailViewModel>())
            if (directory.Policies.FirstOrDefault(p => p.Id == page.Policy.Id) is { } policy)
                page.Update(CaPolicyRow.Of(policy, directory.Names));
    }

    static readonly AppDirectory NoApps = new([], []);

    /// <summary>Opens an app registration's page, or switches to it if it is already open.</summary>
    public void OpenAppRegistration(AppRegistration app) =>
        OpenTab(t => t is AppRegistrationPageViewModel p && p.App.Id == app.Id,
            () => new AppRegistrationPageViewModel(app, SecurityArea.Apps ?? NoApps, _tenant.Records as IAppRecords, _index, OpenUser, OpenEnterpriseApp, _now,
                _tenant.Changes, Evaluate(Capabilities.ManageApps), _tenant.TenantId) { TenantryClientId = _tenant.ClientId });

    /// <summary>Opens an enterprise app's page, or switches to it if it is already open.</summary>
    public void OpenEnterpriseApp(EnterpriseApp app) =>
        OpenTab(t => t is EnterpriseAppPageViewModel p && p.App.Id == app.Id,
            () => new EnterpriseAppPageViewModel(app, SecurityArea.Apps ?? NoApps, _tenant.Records as IAppRecords, _index, OpenUser, OpenGroup, OpenAppRegistration, _now,
                _tenant.Changes, Evaluate(Capabilities.ManageApps), _tenant.TenantId) { TenantryClientId = _tenant.ClientId });

    /// <summary>Opens New App Registration as a popup.</summary>
    void NewApp()
    {
        if (_tenant.Changes is { } changes)
            ShowDialog(new Records.DialogViewModel("New App Registration", TenantName, new Records.NewAppViewModel(changes, CloseDialog)));
    }

    bool EdEditable => _tenant.Changes is not null && _tenant.Records is IEDiscoveryRecords && Evaluate(Capabilities.ManageEDiscovery).IsAvailable;

    /// <summary>What eDiscovery pages and popups share.</summary>
    EdContext EdContextFor() => new((IEDiscoveryRecords)_tenant.Records!, _index, _tenant.Changes, Evaluate(Capabilities.ManageEDiscovery), () => _sites,
        (title, content) => ShowDialog(new Records.DialogViewModel(title, TenantName, content)), CloseDialog, OpenSearch, () => SecurityArea.EDiscovery);

    /// <summary>Opens a case's page, or switches to it if it is already open.</summary>
    public void OpenCase(EdCase eCase) =>
        OpenTab(t => t is EdCasePageViewModel p && p.Case.Id == eCase.Id, () => new EdCasePageViewModel(eCase, EdContextFor()));

    /// <summary>Opens a search's page, or switches to it if it is already open.</summary>
    public void OpenSearch(EdSearch search) =>
        OpenTab(t => t is EdSearchPageViewModel p && p.Search.Name == search.Name && p.Search.CaseName == search.CaseName,
            () => new EdSearchPageViewModel(search, EdContextFor()));

    /// <summary>Opens New Case as a popup.</summary>
    void NewCase()
    {
        if (_tenant.Changes is { } changes)
            ShowDialog(new Records.DialogViewModel("New Case", TenantName,
                new Records.NewCaseViewModel(changes, SecurityArea.EDiscovery?.Cases.Select(c => c.Name) ?? [], CloseDialog)));
    }

    /// <summary>What retention pages and popups share.</summary>
    RetentionContext RetentionContextFor() => new(_index, _tenant.Changes, Evaluate(Capabilities.ManageRetention), () => _sites,
        (title, content) => ShowDialog(new Records.DialogViewModel(title, TenantName, content)), CloseDialog, () => SecurityArea?.Retention, OpenPolicy, OpenLabel);

    /// <summary>Opens a retention policy's page, or switches to it if it is already open.</summary>
    public void OpenPolicy(RetentionPolicy policy) =>
        OpenTab(t => t is RetentionPolicyPageViewModel p && p.Policy.Id == policy.Id, () => new RetentionPolicyPageViewModel(policy, RetentionContextFor()));

    /// <summary>Opens a retention label's page, or switches to it if it is already open.</summary>
    public void OpenLabel(RetentionLabel label) =>
        OpenTab(t => t is RetentionLabelPageViewModel p && p.Label.Id == label.Id, () => new RetentionLabelPageViewModel(label, RetentionContextFor()));

    /// <summary>Opens an adaptive scope's page, or switches to it if it is already open.</summary>
    public void OpenScope(AdaptiveScope scope) =>
        OpenTab(t => t is AdaptiveScopePageViewModel p && p.Scope.Id == scope.Id, () => new AdaptiveScopePageViewModel(scope, RetentionContextFor()));

    /// <summary>Open retention pages show retention as just read; pages of deleted ones close.</summary>
    void FollowRetention()
    {
        if (SecurityArea.Retention is not { } directory)
            return;
        foreach (var page in Tabs.OfType<RetentionPolicyPageViewModel>().ToArray())
            if (!page.Update(directory))
                CloseTab(page);
        foreach (var page in Tabs.OfType<RetentionLabelPageViewModel>().ToArray())
            if (!page.Update(directory))
                CloseTab(page);
        foreach (var page in Tabs.OfType<AdaptiveScopePageViewModel>().ToArray())
            if (!page.Update(directory))
                CloseTab(page);
    }

    /// <summary>Open case and search pages show eDiscovery as just read; pages of deleted ones close.</summary>
    void FollowEDiscovery()
    {
        if (SecurityArea.EDiscovery is not { } directory)
            return;
        foreach (var page in Tabs.OfType<EdCasePageViewModel>().ToArray())
            if (!page.Update(directory))
                CloseTab(page);
        foreach (var page in Tabs.OfType<EdSearchPageViewModel>().ToArray())
            if (!page.Update(directory))
                CloseTab(page);
    }

    /// <summary>Open app pages show the apps as just read.</summary>
    void FollowApps()
    {
        if (SecurityArea.Apps is not { } directory)
            return;
        // A page whose app was deleted closes.
        foreach (var page in Tabs.OfType<AppPageViewModel>().ToArray())
            if (!page.Update(directory))
                CloseTab(page);
    }

    /// <summary>Open role pages show the roles as just read.</summary>
    void FollowRoles()
    {
        if (SecurityArea.Directory is not { } directory)
            return;
        foreach (var page in Tabs.OfType<RoleDetailViewModel>())
            if (directory.Roles.FirstOrDefault(r => r.Role.Id == page.Role.Role.Id) is { } role)
                page.Update(role, directory);
    }

    /// <summary>Mail &amp; security (quarantine, message trace…); null when the tenant has no Exchange reads.</summary>
    public MailSecurity.MailSecurityViewModel? MailSecurity { get; }

    /// <summary>Lists in sidebar order, so each sidebar entry maps to one list tab.</summary>
    IEnumerable<(string Section, DataListViewModel List)> AreaLists =>
        [("users", Users), ("groups", Groups), ("contacts", Contacts), ("devices", Devices), ("sharepoint", SharePoint.Sites), ("sharepoint", SharePoint.OneDrives)];

    /// <summary>Each sidebar entry's tab: a list, or an area with pages of its own.</summary>
    IEnumerable<(string Section, TabViewModel Tab)> AreaTabs =>
    [
        ("users", Users), ("contacts", Contacts), ("groups", Groups), ("devices", DevicesArea), ("apps", AppsArea), ("sharepoint", SharePoint), ("security", SecurityArea), ("health", Health), ("organization", Organization), ("reports", Reports),
        .. MailSecurity is null ? Array.Empty<(string, TabViewModel)>() : [("mail", (TabViewModel)MailSecurity)],
    ];

    IReadOnlyList<DeviceSummary> _devices = [];

    async Task<IReadOnlyList<DeviceSummary>> LoadDevicesAsync(CancellationToken cancellationToken)
    {
        _devices = await _tenant.Directory.GetDevicesAsync(cancellationToken);
        _index.SetDevices(_devices);
        return _devices;
    }

    /// <summary>Opens a device's record page, or switches to it if it is already open.</summary>
    public void OpenDevice(DeviceSummary device)
    {
        var existing = Tabs.OfType<DeviceDetailViewModel>().FirstOrDefault(t => t.Device.Key == device.Key);
        if (existing is null)
        {
            existing = new DeviceDetailViewModel(device, _tenant.Changes, Evaluate(Capabilities.ManageDevices), _now,
                _tenant.Records as IDevicePageRecords, _tenant.Records as IDeviceRecords, _index, OpenUser, OpenGroup);
            Tabs.Add(existing);
        }
        SelectedTab = existing;
    }

    /// <summary>The Devices list's Refresh: Entra's devices (changes) and Intune's (read whole) now, then the list.</summary>
    async Task RefreshDevicesAsync()
    {
        if (IsSyncing)
            return;
        // The list keeps its rows; the wheel says what's being read.
        Devices.ShowLoading("Reading devices from Entra and Intune…");
        try
        {
            var progress = new Progress<string>(Devices.UpdateLoadingText);
            var failed = await SyncAsync(progress, SyncScope.Refresh, _lifetime.Token, devicesOnly: true) is null;
            await Devices.ReloadAsync(_lifetime.Token);
            // After the reload, which clears the list's error line when the local copy reads fine.
            if (failed)
                Devices.ShowLoadError($"Couldn't read devices: {SyncError}");
        }
        catch (OperationCanceledException)
        {
            // The tenant was closed.
        }
        finally
        {
            Devices.ShowLoading(null);
        }
    }

    async Task<IReadOnlyList<UserSummary>> LoadUsersAsync(CancellationToken cancellationToken)
    {
        var users = await _tenant.Directory.GetUsersAsync(cancellationToken);
        _index.SetUsers(users);
        return users;
    }

    async Task<IReadOnlyList<GroupSummary>> LoadGroupsAsync(CancellationToken cancellationToken)
    {
        var groups = await _tenant.Directory.GetGroupsAsync(cancellationToken);
        _index.SetGroups(groups);
        // Lists name their outside members from the contacts (with the lists each is on).
        _index.SetContacts(WithLists(await _tenant.Directory.GetContactsAsync(cancellationToken), groups));
        // Groups of devices name them from the local copy of devices (read here if not yet).
        if (!_index.HasDevices && groups.Any(g => g.Members.Any(m => m.Type == "device")))
            _index.SetDevices(await _tenant.Directory.GetDevicesAsync(cancellationToken));
        return groups;
    }

    async Task<IReadOnlyList<ContactSummary>> LoadContactsAsync(CancellationToken cancellationToken)
    {
        var contacts = WithLists(await _tenant.Directory.GetContactsAsync(cancellationToken), [.. _index.AllGroups]);
        _index.SetContacts(contacts);
        return contacts;
    }

    /// <summary>Each contact with the groups and lists it's a direct member of.</summary>
    static IReadOnlyList<ContactSummary> WithLists(IReadOnlyList<ContactSummary> contacts, IReadOnlyList<GroupSummary> groups)
    {
        var lists = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var g in groups)
            foreach (var m in g.Members)
                if (m.Type == "orgContact")
                {
                    if (!lists.TryGetValue(m.Id, out var on))
                        lists[m.Id] = on = [];
                    on.Add(g.Id);
                }
        return contacts.Select(c => c with { ListIds = lists.TryGetValue(c.Id, out var on) ? on : [] }).ToArray();
    }

    async Task LoadListsAsync(CancellationToken cancellationToken)
    {
        await Users.LoadAsync(cancellationToken);
        await Groups.LoadAsync(cancellationToken);
        await Contacts.LoadAsync(cancellationToken);
        await Devices.LoadAsync(cancellationToken);
        await SharePoint.Sites.LoadAsync(cancellationToken);
        await SharePoint.OneDrives.LoadAsync(cancellationToken);
    }

    async Task ReloadListsAsync(CancellationToken cancellationToken)
    {
        await Users.ReloadAsync(cancellationToken);
        await Groups.ReloadAsync(cancellationToken);
        await Contacts.ReloadAsync(cancellationToken);
        await Devices.ReloadAsync(cancellationToken);
        await SharePoint.Sites.ReloadAsync(cancellationToken);
        await SharePoint.OneDrives.ReloadAsync(cancellationToken);
    }

    /// <summary>Every gated feature and whether this admin can use it here, for the "Your access" panel.</summary>
    public IReadOnlyList<CapabilityRow> Access => Capabilities.All
        .Select(c => new CapabilityRow(c.Title, Evaluate(c)))
        .ToArray();

    [ObservableProperty]
    public partial TabViewModel? SelectedTab { get; set; }

    [ObservableProperty]
    public partial NavSection? SelectedSection { get; set; }

    public Availability Evaluate(Capability capability) => CapabilityEvaluator.Evaluate(capability, _tenant.Context);

    /// <summary>
    /// Shows the tenant. A tenant opened before shows its local copy at once and checks for
    /// changes behind it; one opened for the first time downloads the directory first, with
    /// progress in the list.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        // Closing the tenant (Switch Tenant) stops a first download that's still running.
        if (!cancellationToken.CanBeCanceled)
            cancellationToken = _lifetime.Token;
        if (_tenant.Sync is not { } sync)
        {
            await LoadListsAsync(cancellationToken);
            return;
        }

        // Background reads (mailbox sizes and replies) finish on a worker thread; the lists are
        // re-read back on this (the UI) thread.
        var ui = SynchronizationContext.Current;
        sync.BackgroundUpdated += (_, _) =>
        {
            if (ui is null)
                _ = AfterBackgroundUpdateAsync();
            else
                ui.Post(_ => _ = AfterBackgroundUpdateAsync(), null);
        };
        sync.BackgroundStatusChanged += (_, _) =>
        {
            if (ui is null)
                BackgroundText = sync.BackgroundStatus;
            else
                ui.Post(_ => BackgroundText = sync.BackgroundStatus, null);
        };

        if (sync.LastSyncedAt is null)
        {
            const string first = "Downloading the directory for the first time…";
            // Every list the download fills shows the wheel, not "nothing matches", until it's done.
            DataListViewModel[] filling = [Users, Groups, Contacts, Devices, SharePoint.Sites, SharePoint.OneDrives];
            foreach (var list in filling)
                list.ShowLoading(first);
            var progress = new Progress<string>(text =>
            {
                foreach (var list in filling)
                    list.UpdateLoadingText(text);
            });
            var ok = await SyncAsync(progress, SyncScope.Everything, cancellationToken) is not null;
            await LoadListsAsync(cancellationToken);
            if (!ok)
            {
                var message = $"Couldn't download the directory: {SyncError} Use Refresh (bottom left) to try again.";
                foreach (var list in filling)
                    list.ShowLoadError(message);
            }
        }
        else
        {
            await LoadListsAsync(cancellationToken);
            if (await SyncAsync(null, SyncScope.Changes, cancellationToken) > 0)
                await FollowLocalCopyAsync();
        }

        _ready = true;
        // The opening check failed (a Microsoft hiccup): one more try in a minute.
        if (SyncError is not null)
            RetrySoon();
        // Choosing a record or ticking rows checks first, so what's shown and changed is current.
        foreach (var list in new[] { Users, Groups, Contacts, Devices, SharePoint.Sites, SharePoint.OneDrives })
            list.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(DataListViewModel.SelectedRow) or nameof(DataListViewModel.SelectedRows))
                    CheckSoon(Freshness.ForRecord);
            };
        StartChecking();
    }

    async Task AfterBackgroundUpdateAsync()
    {
        try
        {
            await FollowLocalCopyAsync();
            OnPropertyChanged(nameof(SyncTip));
        }
        catch (OperationCanceledException)
        {
            // The tenant was closed meanwhile.
        }
    }

    CancellationTokenSource? _checking;

    /// <summary>How often to check for changes: the tenant's setting, else the app's default; null for never.</summary>
    TimeSpan? ChangesInterval => _tenant.SyncSettings?.Load() is { } s
        ? s.ChangesMinutes > 0 ? TimeSpan.FromMinutes(s.ChangesMinutes) : null
        : _syncInterval;

    /// <summary>(Re)starts the periodic check, e.g. after the interval is changed in Settings.</summary>
    void StartChecking()
    {
        _checking?.Cancel();
        _checking?.Dispose();
        _checking = null;
        // Not once the tenant has closed (its lifetime is then cancelled and disposed).
        if (_lifetime.IsCancellationRequested || _syncInterval is null || ChangesInterval is not { } interval)
            return;
        _checking = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = CheckPeriodicallyAsync(interval, _checking.Token);
        OnPropertyChanged(nameof(SyncTip));
    }

    // ---- Settings -------------------------------------------------------------------------

    public bool HasSettings => _tenant.SyncSettings is not null;

    [RelayCommand]
    void OpenSettings()
    {
        if (_tenant.SyncSettings is not { } store)
            return;
        ShowDialog(new Records.DialogViewModel("Settings", TenantName,
            new SettingsViewModel(TenantName, store, _tenant.Sync, SyncNowAsync, StartChecking, _now, this, _tenant.PasswordStyle), Footnote: null));
    }

    /// <summary>Settings' "Check everything now" and "Download everything again".</summary>
    async Task SyncNowAsync(SyncScope scope)
    {
        if (await SyncAsync(null, scope, _lifetime.Token) is null)
            throw new InvalidOperationException(SyncError ?? "The sync failed.");
        await FollowLocalCopyAsync();
    }

    // ---- Sync status ----------------------------------------------------------------------

    public bool HasSync => _tenant.Sync is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncText), nameof(SyncTip), nameof(HasSyncError), nameof(IsSyncOk), nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    public partial bool IsSyncing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncText), nameof(SyncTip), nameof(HasSyncError), nameof(IsSyncOk))]
    public partial string? SyncError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncText), nameof(SyncTip))]
    public partial DateTimeOffset? LastSyncedAt { get; private set; }

    /// <summary>What the running sync is doing now; null between syncs.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncText))]
    public partial string? SyncStep { get; private set; }

    /// <summary>The background read's progress ("Mailbox sizes: 120 of 604"), shown under the status line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundText), nameof(IsBusy))]
    public partial string? BackgroundText { get; private set; }

    public bool HasBackgroundText => BackgroundText is not null;

    /// <summary>
    /// A sync or the background read is running. While it is, the status area keeps all its rows
    /// (step, bar, background line), so it doesn't jump as messages and steps come and go.
    /// </summary>
    public bool IsBusy => IsSyncing || HasBackgroundText;

    public bool HasSyncError => SyncError is not null && !IsSyncing;

    public bool IsSyncOk => SyncError is null && !IsSyncing;

    /// <summary>The status line: a clock time rather than "5 min ago", which would go stale on screen.</summary>
    public string SyncText =>
        IsSyncing ? Display.KeepCountTogether(SyncStep ?? "Checking for changes…")
        : SyncError is not null ? "Couldn't update"
        : LastSyncedAt is { } at ? $"Updated {Display.Clock(at, _now())}"
        : "Not downloaded yet";

    public string SyncTip
    {
        get
        {
            var where = _tenant.Sync?.IsPersistent == false
                ? "This computer has no secure key store, so the copy is kept in memory and downloaded again each time."
                : "The copy is encrypted on this computer.";
            var when = LastSyncedAt is { } at ? $"Last brought up to date {Display.Exact(at)}. " : "";
            var error = SyncError is not null && !IsSyncing ? $"The last check failed: {SyncError} " : "";
            var notes = _tenant.Sync?.Notes is { Count: > 0 } n ? string.Join(" ", n) + " " : "";
            var every = ChangesInterval is { } i ? $"and every {i.TotalMinutes:0} minutes while it's open" : "and when you click Refresh";
            return $"{error}{notes}{when}Lists read a local copy of the directory, so they are instant. " +
                   $"Tenantry checks for changes when you open the tenant {every}; " +
                   $"mailboxes, their sizes and last sign-in times are re-read less often (see Settings). {where} " +
                   "Click Refresh to check everything now.";
        }
    }

    bool CanRefresh => HasSync && !IsSyncing;

    /// <summary>Checks everything now (including the hourly reads) and updates the lists if anything changed.</summary>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    async Task Refresh()
    {
        if (await SyncAsync(null, SyncScope.Refresh, _lifetime.Token) > 0)
            await FollowLocalCopyAsync();
    }

    /// <summary>
    /// Before an export: checks for changes now (waiting for a check already running) and reloads
    /// the lists when there were any. Null when up to date; otherwise a note for the export.
    /// </summary>
    async Task<string?> BringUpToDateAsync(TimeSpan maxAge)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (IsSyncing && waited.Elapsed < TimeSpan.FromMinutes(2) && !_lifetime.IsCancellationRequested)
            await Task.Delay(250, _lifetime.Token);
        if (IsSyncing)
            return "A check for changes is still running, so this uses the copy as it is.";
        // Checked recently enough (perhaps by the check just waited for): nothing to ask.
        if (SyncError is null && LastSyncedAt is { } last && _now() - last < maxAge)
            return null;
        var changed = await SyncAsync(null, SyncScope.Changes, _lifetime.Token);
        if (changed is null)
            return $"Couldn't check for changes ({SyncError}), so this uses the copy from {(LastSyncedAt is { } at ? Display.Exact(at) : "earlier")}.";
        if (changed > 0)
            await FollowLocalCopyAsync();
        return null;
    }

    /// <summary>Runs one sync; returns the number of changes, or null if it failed (see <see cref="SyncError"/>).</summary>
    /// <param name="devicesOnly">Re-read only the devices (the Devices list's Refresh).</param>
    async Task<int?> SyncAsync(IProgress<string>? progress, SyncScope scope, CancellationToken cancellationToken, bool devicesOnly = false, bool sitesOnly = false)
    {
        if (_tenant.Sync is not { } sync)
            return 0;
        IsSyncing = true;
        // Every sync's steps reach the status line (and Settings), not only a first download's.
        var steps = new Progress<string>(step => SyncStep = step);
        IProgress<string> report = progress is null ? steps : new BothProgress(progress, steps);
        try
        {
            // Off the UI thread: a first download parses and writes thousands of objects.
            var changed = await Task.Run(() => devicesOnly ? sync.SyncDevicesAsync(report, cancellationToken)
                : sitesOnly ? sync.SyncSitesAsync(report, cancellationToken)
                : sync.SyncAsync(report, scope, cancellationToken), cancellationToken);
            SyncError = null;
            // Earlier failed checks are over: their reports leave the Errors list.
            Tenantry.Core.Diagnostics.ErrorLog.Resolve(SyncErrorSource);
            return changed;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            SyncError = Friendly.Message(e);
            Tenantry.Core.Diagnostics.ErrorLog.Tag(e, SyncErrorSource);
            RetrySoon();
            return null;
        }
        finally
        {
            LastSyncedAt = sync.LastSyncedAt;
            IsSyncing = false;
            SyncStep = null;
        }
    }

    sealed class BothProgress(IProgress<string> first, IProgress<string> second) : IProgress<string>
    {
        public void Report(string value)
        {
            first.Report(value);
            second.Report(value);
        }
    }

    /// <summary>Reports of failed checks for changes, which clear when a check succeeds.</summary>
    const string SyncErrorSource = "sync";

    /// <summary>After a failed check, how long until one more try (instead of the full interval).</summary>
    static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(1);

    bool _retryPending;

    /// <summary>
    /// A check failed (often a brief Microsoft hiccup): try once more in a minute, so the warning
    /// clears soon rather than at the next regular check. One retry waits at a time.
    /// </summary>
    void RetrySoon()
    {
        if (_retryPending || !_ready || _lifetime.IsCancellationRequested)
            return;
        _retryPending = true;
        _ = RetryAsync();

        async Task RetryAsync()
        {
            try
            {
                await Task.Delay(RetryAfterFailure, _lifetime.Token);
                _retryPending = false;
                if (SyncError is not null && !IsSyncing && await SyncAsync(null, SyncScope.Changes, _lifetime.Token) > 0)
                    await FollowLocalCopyAsync();
            }
            catch (OperationCanceledException)
            {
                // The tenant closed.
            }
            finally
            {
                _retryPending = false;
            }
        }
    }

    async Task CheckPeriodicallyAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (!IsSyncing && await SyncAsync(null, SyncScope.Changes, cancellationToken) > 0)
                    await FollowLocalCopyAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // The tenant was closed.
        }
    }

    /// <summary>Stops the periodic check and closes the tenant's local database.</summary>
    public void Dispose()
    {
        foreach (var console in Tabs.OfType<PowerShellConsoleViewModel>().ToArray())
            console.Dispose();
        // Audit searches stop being checked on, and open search pages stop following their runs.
        SecurityArea.AuditLog.Dispose();
        foreach (var page in Tabs.OfType<EdSearchPageViewModel>().ToArray())
            page.Dispose();
        // Exports stop checking this tenant (another may already have opened and taken over).
        if (Freshness.BringUpToDate == (Func<TimeSpan, Task<string?>>)BringUpToDateAsync)
            Freshness.BringUpToDate = null;
        _lifetime.Cancel();
        _lifetime.Dispose();
        // The background reads (mailbox details, the log archive) stop before the local copy closes.
        (_tenant.Sync as IDisposable)?.Dispose();
        _tenant.Resources?.Dispose();
    }

    /// <summary>
    /// The sidebar picks the area; the first tab is always that area's list, so the two never
    /// show the same thing twice. Record tabs after it stay open across areas.
    /// </summary>
    /// <summary>A record shows Microsoft 365 as it is (within 30 seconds); a list or report within 2 minutes.</summary>
    partial void OnSelectedTabChanged(TabViewModel? value) =>
        CheckSoon(value is UserDetailViewModel or GroupDetailViewModel or ContactDetailViewModel or SiteDetailViewModel or DeviceDetailViewModel
            ? Freshness.ForRecord : Freshness.ForList);

    /// <summary>Set once the tenant's first load and check are done; before that, the opening check covers it.</summary>
    bool _ready;

    /// <summary>
    /// Checks for changes behind the screen when the copy is older than <paramref name="maxAge"/>;
    /// lists and open records update when it's done. Quiet: a failure shows on the status line.
    /// </summary>
    void CheckSoon(TimeSpan maxAge)
    {
        if (!_ready || _tenant.Sync is null || _lifetime.IsCancellationRequested || IsSyncing
            || (SyncError is null && LastSyncedAt is { } last && _now() - last < maxAge))
            return;
        _ = CheckQuietlyAsync(maxAge);
    }

    async Task CheckQuietlyAsync(TimeSpan maxAge)
    {
        try
        {
            await BringUpToDateAsync(maxAge);
        }
        catch (OperationCanceledException)
        {
            // The tenant closed meanwhile.
        }
    }

    partial void OnSelectedSectionChanged(NavSection? value)
    {
        foreach (var (section, tab) in AreaTabs)
        {
            if (value?.Key != section)
                continue;
            if (Tabs.Count == 0)
                Tabs.Add(tab);
            else if (Tabs[0] != tab)
                Tabs[0] = tab;
            SelectedTab = tab;
        }
        if (value?.Key == "security")
            SecurityArea.Shown();
        if (value?.Key == "apps")
            AppsArea.Shown();
        if (value?.Key == "reports")
            Reports.Shown();
        if (value?.Key == "health")
            Health.Shown();
        if (value?.Key == "organization")
            Organization.Shown();
    }

    /// <summary>The tab strip only appears once a record is open beside the list.</summary>
    public bool HasRecordTabs => Tabs.Count > 1;

    /// <summary>Opens a user's record page, or switches to it if it is already open.</summary>
    public void OpenUser(UserSummary user)
    {
        var existing = Tabs.OfType<UserDetailViewModel>().FirstOrDefault(t => t.User.Id == user.Id);
        if (existing is null)
        {
            existing = NewUserPage(user);
            existing.LoadMailInBackground();
            Tabs.Add(existing);
        }
        SelectedTab = existing;
        _ = CheckAsync(existing, force: false);
    }

    /// <summary>A user's record (page or preview), editable when the tenant and the admin's role allow.</summary>
    UserDetailViewModel NewUserPage(UserSummary user) =>
        Fresh(new UserDetailViewModel(user, _now(), _tenant.Changes, Evaluate(Capabilities.EditUsers), _tenant.Records, ShowDialog, CloseDialog, _index,
            OpenUser, OpenGroup, this));

    // ---- Workflows --------------------------------------------------------------------------

    /// <summary>Opens the offboarding checklist for one person or several (record page, selection panel).</summary>
    public void Offboard(IReadOnlyList<UserSummary> people)
    {
        if (_tenant.Changes is not { } pipeline || people.Count == 0 || !Evaluate(Capabilities.EditUsers).IsAvailable)
            return;
        var workflow = new Workflows.OffboardingViewModel(people, _index, _tenant.Records, pipeline, TenantName, CloseDialog);
        ShowDialog(new Records.DialogViewModel(workflow.Heading, workflow.Subtitle, workflow, Footnote: null));
        _ = workflow.LoadManagersAsync();
    }

    /// <summary>Opens the compromised-account response for one person or several.</summary>
    /// <summary>From a person's OneDrive tab: Find Files, looking in their OneDrive.</summary>
    public bool FindFiles(UserSummary person)
    {
        if (SharePoint.FindFiles is not { } find || !find.StartFor(person))
            return false;
        SelectedSection = Sections.First(s => s.Key == "sharepoint");
        SharePoint.ShowFindFiles();
        return true;
    }

    public void RespondToCompromise(IReadOnlyList<UserSummary> people)
    {
        if (_tenant.Changes is not { } pipeline || people.Count == 0 || !Evaluate(Capabilities.EditUsers).IsAvailable)
            return;
        var workflow = new Workflows.CompromiseViewModel(people, _tenant.Records, pipeline, CloseDialog);
        ShowDialog(new Records.DialogViewModel(workflow.Heading, workflow.Subtitle, workflow, Footnote: null));
    }

    // ---- Permissions ----------------------------------------------------------------------

    /// <summary>Permissions this version needs that the tenant hasn't granted yet (empty when all is well).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMissingPermissions), nameof(PermissionsText), nameof(PermissionsList))]
    public partial IReadOnlyList<string> MissingPermissions { get; private set; } = [];

    public bool HasMissingPermissions => MissingPermissions.Count > 0 && _tenant.UpdatePermissions is not null;

    public string PermissionsText
    {
        get
        {
            var uses = MissingPermissions.Select(Core.Permissions.TenantryPermissions.Purpose).OfType<string>().Distinct().ToArray();
            return $"Some features need {(MissingPermissions.Count == 1 ? "a permission" : $"{MissingPermissions.Count} permissions")} {TenantName} hasn't granted Tenantry yet" +
                   (uses.Length > 0 ? $" ({string.Join("; ", uses)})" : "") +
                   ". A Global Administrator or Cloud Application Administrator can grant them in one step; you'll sign in to approve.";
        }
    }

    public string PermissionsList => "Missing: " + string.Join(", ", MissingPermissions);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GrantPermissionsCommand))]
    public partial bool IsGrantingPermissions { get; private set; }

    [ObservableProperty]
    public partial string? PermissionsStatus { get; private set; }

    bool CanGrantPermissions => !IsGrantingPermissions;

    /// <summary>Runs the one-step setup again for this tenant, which grants whatever is missing.</summary>
    [RelayCommand(CanExecute = nameof(CanGrantPermissions))]
    async Task GrantPermissions()
    {
        if (_tenant.UpdatePermissions is not { } update)
            return;
        IsGrantingPermissions = true;
        PermissionsStatus = "Sign in as an administrator in your browser to approve…";
        try
        {
            MissingPermissions = await update(new Progress<string>(s => PermissionsStatus = s), _lifetime.Token);
            PermissionsStatus = MissingPermissions.Count == 0 ? null : $"Still missing after setup: {string.Join(", ", MissingPermissions)}.";
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            PermissionsStatus = $"Couldn't grant the permissions: {Friendly.Message(e)}";
        }
        finally
        {
            IsGrantingPermissions = false;
        }
    }

    // ---- Popups ---------------------------------------------------------------------------

    /// <summary>The popup over the window (a record tab from the preview, Reset password, …), or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDialog))]
    public partial Records.DialogViewModel? Dialog { get; private set; }

    public bool HasDialog => Dialog is not null;

    public void ShowDialog(Records.DialogViewModel dialog) => Dialog = dialog;

    /// <summary>The Errors button and the sync line's See Details: this session's errors, in full, to copy.</summary>
    [RelayCommand]
    void OpenErrors() => ShowDialog(new Records.DialogViewModel("Errors This Session", TenantName, ErrorsViewModel.Current, Footnote: null) { Wide = true });

    /// <summary>Settings watches the sync while open; it lets go when its popup closes.</summary>
    partial void OnDialogChanged(Records.DialogViewModel? oldValue, Records.DialogViewModel? newValue)
    {
        (oldValue?.Content as SettingsViewModel)?.Dispose();
        (oldValue?.Content as Records.DeletedGroupsViewModel)?.Dispose();
    }

    [RelayCommand]
    public void CloseDialog() => Dialog = null;

    // ---- PowerShell -----------------------------------------------------------------------

    /// <summary>This tenant has a PowerShell console (the demo has a pretend one).</summary>
    public bool HasPowerShell => _tenant.PowerShell is not null;

    /// <summary>Opens the console (one per tenant), or switches to it.</summary>
    [RelayCommand]
    void OpenPowerShell() => OpenConsole(null);

    /// <summary>Opens the console with <paramref name="script"/> in its box, ready to read and run.</summary>
    public void OpenConsole(string? script)
    {
        if (_tenant.PowerShell is not { } start)
            return;
        OpenTab(t => t is PowerShellConsoleViewModel, () => new PowerShellConsoleViewModel(start(), _tenant.Changes, TenantName, IsDemo));
        if (script is not null && SelectedTab is PowerShellConsoleViewModel console)
            console.Insert(script);
    }

    /// <summary>The PowerShell for one change or several, in a popup with Copy and Open in Console.</summary>
    public void ShowPowerShell(IReadOnlyList<Tenantry.Core.Changes.ChangeOp> changes)
    {
        if (_tenant.Scripts is not { } scripts || changes.Count == 0)
            return;
        var script = changes.Count == 1 && scripts.For(changes[0]) is { } one
            ? one
            : Tenantry.Core.PowerShell.ChangeScripts.Batch(scripts, changes);
        var title = changes.Count == 1 ? $"PowerShell: {changes[0].Label}" : $"PowerShell for {changes.Count} Changes";
        var subtitle = changes.Count == 1 ? changes[0].Target.Name : TenantName;
        ShowDialog(new Records.DialogViewModel(title, subtitle,
            new PowerShellScriptViewModel(script, HasPowerShell ? text => { CloseDialog(); OpenConsole(text); } : null),
            "What Tenantry sends for this, as PowerShell. Tenantry also checks each change afterward; those checks aren't shown here."));
    }
    // ---- Changes --------------------------------------------------------------------------

    /// <summary>The Pending changes tray and Test mode banner; null where the tenant can't be edited.</summary>
    public PendingChangesViewModel? Pending { get; }

    /// <summary>After changes apply: lists re-read the local copy (already updated by read-back), open records follow, then the records touched read again.</summary>
    async Task AfterChangesAppliedAsync()
    {
        await FollowLocalCopyAsync();
        RefreshTouchedPages();
    }

    /// <summary>Lists re-read the local copy, and open records and previews show what's in it now.</summary>
    async Task FollowLocalCopyAsync()
    {
        await ReloadListsAsync(_lifetime.Token);
        foreach (var page in Tabs.OfType<UserDetailViewModel>())
        {
            if (_index.User(page.User.Id) is { } updated)
                page.Update(updated);
        }
        foreach (var page in Tabs.OfType<GroupDetailViewModel>().ToArray())
        {
            // A deleted group's page closes.
            if (_index.Group(page.Group.Id) is { } updated)
                page.Update(updated);
            else
                CloseTab(page);
        }
        foreach (var page in Tabs.OfType<ContactDetailViewModel>().ToArray())
        {
            // A deleted contact's page closes.
            if (_index.Contact(page.Contact.Id) is { } updated)
                page.Update(updated);
            else
                CloseTab(page);
        }
        foreach (var page in Tabs.OfType<SiteDetailViewModel>())
        {
            if (_sites.FirstOrDefault(s => s.Id == page.Site.Id) is { } updated)
                page.Update(updated);
        }
        var devices = Tabs.OfType<DeviceDetailViewModel>().ToArray();
        if (devices.Length > 0)
        {
            var current = (await _tenant.Directory.GetDevicesAsync(_lifetime.Token)).ToDictionary(d => d.Key, StringComparer.Ordinal);
            foreach (var page in devices)
                if (current.TryGetValue(page.Device.Key, out var updated))
                    page.Update(updated);
        }
        // The previews follow the same way.
        if (Users.PreviewModel is UserDetailViewModel userPreview && _index.User(userPreview.User.Id) is { } u)
            userPreview.Update(u);
        if (Groups.PreviewModel is GroupDetailViewModel groupPreview && _index.Group(groupPreview.Group.Id) is { } g)
            groupPreview.Update(g);
        if (Contacts.PreviewModel is ContactDetailViewModel contactPreview && _index.Contact(contactPreview.Contact.Id) is { } c)
            contactPreview.Update(c);
    }

    /// <summary>Opens a group's record page, or switches to it if it is already open.</summary>
    public void OpenGroup(GroupSummary group)
    {
        var existing = Tabs.OfType<GroupDetailViewModel>().FirstOrDefault(t => t.Group.Id == group.Id);
        if (existing is null)
        {
            existing = NewGroupPage(group);
            Tabs.Add(existing);
        }
        SelectedTab = existing;
        _ = CheckAsync(existing, force: false);
    }

    GroupDetailViewModel NewGroupPage(GroupSummary group) =>
        Fresh(new GroupDetailViewModel(group, _index, OpenUser, OpenGroup, _tenant.Changes, Evaluate(Capabilities.EditUsers), ShowDialog, CloseDialog,
            OpenContact, _tenant.Changes is not null && Evaluate(Capabilities.EditUsers).IsAvailable ? (g, typed) => NewContact(typed, g) : null,
            _tenant.Records as IGroupRecords));

    /// <summary>Opens a contact's page, or switches to it if it is already open.</summary>
    public void OpenContact(ContactSummary contact)
    {
        if (Dialog is not null)
            CloseDialog();
        OpenTab(t => t is ContactDetailViewModel p && p.Contact.Id == contact.Id, () => NewContactPage(contact, preview: false));
    }

    /// <summary>A contact's record: the preview offers its page; the page is the page.</summary>
    ContactDetailViewModel NewContactPage(ContactSummary contact, bool preview) =>
        new(_index.Contact(contact.Id) ?? contact, _index, _tenant.Changes, Evaluate(Capabilities.EditUsers), OpenGroup, preview ? OpenContact : null);

    /// <summary>Opens New Contact: from the Contacts list, or from a list (which it then joins).</summary>
    void NewContact(string? email, GroupSummary? list)
    {
        if (_tenant.Changes is { } changes)
            ShowDialog(new Records.DialogViewModel("New Contact", list?.DisplayName ?? TenantName,
                new Records.NewContactViewModel(changes, _index, CloseDialog, email, list)));
    }

    // ---- Ctrl+K ---------------------------------------------------------------------------

    PaletteViewModel? _palette;

    public PaletteViewModel Palette => _palette ??= new PaletteViewModel(PaletteEntries, () => IsPaletteOpen = false);

    [ObservableProperty]
    public partial bool IsPaletteOpen { get; set; }

    [RelayCommand]
    void OpenPalette()
    {
        Palette.Reset();
        IsPaletteOpen = true;
    }

    /// <summary>Everyone, every group and every list view, built when the palette first searches.</summary>
    IReadOnlyList<PaletteEntry> PaletteEntries()
    {
        var entries = new List<PaletteEntry>();
        foreach (var u in _index.AllUsers)
        {
            var address = u.Kind == UserKind.Guest && u.Mail is { Length: > 0 } m ? m : u.UserPrincipalName;
            var searchText = string.Join(' ', [u.DisplayName, u.UserPrincipalName, u.Mail, u.Department, u.JobTitle,
                .. u.Mailbox?.Aliases ?? []]).ToLowerInvariant();
            entries.Add(new PaletteEntry("User", u.DisplayName, u.Department is { Length: > 0 } d ? $"{address} · {d}" : address,
                "Person", searchText, () => OpenUser(u)));
        }
        foreach (var g in _index.AllGroups)
        {
            var searchText = string.Join(' ', g.DisplayName, g.Mail, g.Description, GroupSummary.KindName(g.Kind)).ToLowerInvariant();
            entries.Add(g.IsMailbox
                ? new PaletteEntry("Mailbox", g.DisplayName, $"{g.Mail} · {GroupSummary.KindName(g.Kind)}", "Mail", searchText, () => OpenGroup(g))
                : new PaletteEntry("Group", g.DisplayName, g.Mail ?? GroupSummary.KindName(g.Kind), "People", searchText, () => OpenGroup(g)));
        }
        foreach (var c in _index.AllContacts)
        {
            var searchText = string.Join(' ', c.DisplayName, c.Email, c.Company, "contact").ToLowerInvariant();
            entries.Add(new PaletteEntry("Contact", c.DisplayName, string.Join(" · ", new[] { c.Email, c.Company }.Where(s => !string.IsNullOrEmpty(s))),
                "ContactCard", searchText, () =>
                {
                    SelectedSection = Sections.First(x => x.Key == "contacts");
                    OpenContact(c);
                }));
        }
        foreach (var d in _devices)
        {
            var searchText = string.Join(' ', d.Name, d.UserName, d.UserPrincipalName, d.Serial, d.Model, d.Platform).ToLowerInvariant();
            entries.Add(new PaletteEntry("Device", d.Name, d.UserName is { } user ? $"{d.Platform} · {user}" : d.Platform,
                DeviceList.IconFor(d), searchText, () => OpenDevice(d)));
        }
        foreach (var s in _sites)
        {
            var searchText = string.Join(' ', s.Title, s.Url, s.OwnerName, SiteSummary.KindName(s.Kind)).ToLowerInvariant();
            var isDrive = s.Kind == SiteKind.OneDrive;
            entries.Add(new PaletteEntry(isDrive ? "OneDrive" : "Site", s.Title, s.Url, isDrive ? "Cloud" : "Globe", searchText, () =>
            {
                SelectedSection = Sections.First(x => x.Key == "sharepoint");
                SharePoint.SelectedPage = SharePointAreaViewModel.Pages[isDrive ? 1 : 0];
                OpenSite(s);
            }));
        }
        foreach (var (section, list) in AreaLists)
        {
            foreach (var view in list.Views)
            {
                entries.Add(new PaletteEntry("View", view.Name, $"{list.Title} view", "Filter",
                    $"{view.Name} {list.Title} view".ToLowerInvariant(), () => ShowView(list, view)));
            }
        }
        return entries;
    }

    /// <summary>Shows one of the area lists with a view applied (from Ctrl+K or a report).</summary>
    public void ShowView(DataListViewModel list, SavedViewItem view)
    {
        if (AreaLists.FirstOrDefault(a => a.List == list).Section is not { } section)
            return;
        SelectedSection = Sections.First(s => s.Key == section);
        if (list == Devices)
            DevicesArea.SelectedPage = DevicesAreaViewModel.Pages[0];
        if (list == SharePoint.Sites || list == SharePoint.OneDrives)
            SharePoint.SelectedPage = SharePointAreaViewModel.Pages[list == SharePoint.Sites ? 0 : 1];
        list.ApplyView(view);
    }

    /// <summary>The local copy by id, rebuilt on each load, so group pages can name their members.</summary>
    sealed class DirectoryIndex : IDirectoryIndex
    {
        Dictionary<string, UserSummary> _users = new(StringComparer.Ordinal);
        Dictionary<string, UserSummary> _byUpn = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, GroupSummary> _groups = new(StringComparer.Ordinal);
        Dictionary<string, DeviceSummary> _devices = new(StringComparer.Ordinal);

        public bool HasDevices => _devices.Count > 0;

        public void SetDevices(IReadOnlyList<DeviceSummary> devices)
        {
            var byId = new Dictionary<string, DeviceSummary>(devices.Count, StringComparer.Ordinal);
            foreach (var d in devices)
                if (d.ObjectId is { } id)
                    byId.TryAdd(id, d);
            _devices = byId;
        }

        public DeviceSummary? Device(string id) => _devices.GetValueOrDefault(id);

        Dictionary<string, ContactSummary> _contacts = new(StringComparer.Ordinal);

        public bool HasContacts => _contacts.Count > 0;

        public void SetContacts(IReadOnlyList<ContactSummary> contacts) => _contacts = contacts.ToDictionary(c => c.Id, StringComparer.Ordinal);

        public ContactSummary? Contact(string id) => _contacts.GetValueOrDefault(id);

        public IEnumerable<ContactSummary> AllContacts => _contacts.Values;

        public void SetUsers(IReadOnlyList<UserSummary> users)
        {
            _users = users.ToDictionary(u => u.Id, StringComparer.Ordinal);
            var byUpn = new Dictionary<string, UserSummary>(users.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var u in users)
                byUpn.TryAdd(u.UserPrincipalName, u);
            _byUpn = byUpn;
        }

        public UserSummary? UserByUpn(string upn) => _byUpn.GetValueOrDefault(upn);

        public void SetGroups(IReadOnlyList<GroupSummary> groups) => _groups = groups.ToDictionary(g => g.Id, StringComparer.Ordinal);

        public IEnumerable<UserSummary> AllUsers => _users.Values;

        public IEnumerable<GroupSummary> AllGroups => _groups.Values;

        public UserSummary? User(string id) => _users.GetValueOrDefault(id);

        public GroupSummary? Group(string id) => _groups.GetValueOrDefault(id);
    }

    public void OpenTab(Func<TabViewModel, bool> existing, Func<TabViewModel> create)
    {
        var tab = Tabs.FirstOrDefault(existing);
        if (tab is null)
        {
            tab = create();
            Tabs.Add(tab);
        }
        SelectedTab = tab;
    }

    [RelayCommand]
    public void CloseTab(TabViewModel tab)
    {
        if (!tab.CanClose)
            return;
        var index = Tabs.IndexOf(tab);
        if (index < 0)
            return;
        Tabs.RemoveAt(index);
        (tab as IDisposable)?.Dispose();
        if (SelectedTab == tab || SelectedTab is null)
            SelectedTab = Tabs[Math.Min(index, Tabs.Count - 1)];
    }

    [RelayCommand]
    void SwitchTenant() => _switchTenant();
}

public sealed record CapabilityRow(string Title, Availability Availability)
{
    public string State => Availability.IsAvailable ? "Available" : Availability.Reason ?? "Unavailable";
    public string BadgeText => Availability.IsAvailable ? "Available" : "Unavailable";
    public BadgeKind BadgeKind => Availability.IsAvailable ? BadgeKind.Success : BadgeKind.Neutral;
    public string? Reason => Availability.Reason;
}
