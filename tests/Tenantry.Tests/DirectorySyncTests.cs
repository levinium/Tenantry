using System.Net;
using System.Text.Json.Nodes;
using Tenantry.Core.Cache;
using Tenantry.Core.Capabilities;
using Tenantry.Core.Directory;
using Tenantry.Graph;
using Tenantry.Tests.Fakes;
using Tenantry.ViewModels;

namespace Tenantry.Tests;

public class DirectorySyncTests
{
    static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);
    const string Base = "https://graph.microsoft.com/v1.0/";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Two pages of users (a delta link at the end), one license, sign-in times for one user and
    // for someone not in the directory (who must not be invented). Two pages of groups: g1's
    // members arrive split across both pages, g2 has none; g1 is a Team. groupChanges is what
    // the groups delta link returns on the next sync (nothing, by default).
    static FakeHttp FirstRun(string groupChanges = """{"value":[],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/groups/delta?$deltatoken=gd2"}""") => new FakeHttp()
        .On(HttpMethod.Get, "groups/delta?$select", $$$"""
            {"value":[
              {"id":"g1","displayName":"Finance","mailEnabled":true,"securityEnabled":false,"groupTypes":["Unified"],
               "members@delta":[{"@odata.type":"#microsoft.graph.user","id":"u1"},{"@odata.type":"#microsoft.graph.user","id":"u2"}]}],
             "@odata.nextLink":"{{{Base}}}groups/delta?$skiptoken=gpage2"}
            """)
        .On(HttpMethod.Get, "$skiptoken=gpage2", $$$"""
            {"value":[
              {"id":"g1","members@delta":[{"@odata.type":"#microsoft.graph.group","id":"g2"}],
               "owners@delta":[{"@odata.type":"#microsoft.graph.user","id":"u1"}]},
              {"id":"g2","displayName":"Old Printer Access","mailEnabled":false,"securityEnabled":true,"groupTypes":[]}],
             "@odata.deltaLink":"{{{Base}}}groups/delta?$deltatoken=gd1"}
            """)
        .On(HttpMethod.Get, "$deltatoken=gd1", groupChanges)
        .On(HttpMethod.Get, "/domains?", """{"value":[{"id":"contoso.example","isVerified":true}]}""")
        .On(HttpMethod.Get, "resourceProvisioningOptions", """{"value":[{"id":"g1"}]}""")
        .On(HttpMethod.Get, "/subscribedSkus", """{"value":[{"skuId":"05e9a617-0261-4cee-bb44-138d3ef5d965","skuPartNumber":"SPE_E3"}]}""")
        .On(HttpMethod.Get, "users/delta?$select", $$"""
            {"value":[
              {"id":"u1","displayName":"Ada","userPrincipalName":"ada@contoso.example","accountEnabled":true,"assignedLicenses":[{"skuId":"05e9a617-0261-4cee-bb44-138d3ef5d965"}]},
              {"id":"u2","displayName":"Bo","userPrincipalName":"bo@contoso.example","accountEnabled":true,"assignedLicenses":[]}],
             "@odata.nextLink":"{{Base}}users/delta?$skiptoken=page2"}
            """)
        .On(HttpMethod.Get, "$skiptoken=page2", $$"""
            {"value":[{"id":"u3","displayName":"Cy","userPrincipalName":"cy@contoso.example","accountEnabled":false}],
             "@odata.deltaLink":"{{Base}}users/delta?$deltatoken=d1"}
            """)
        .On(HttpMethod.Get, "users?$select=id,signInActivity", """
            {"value":[
              {"id":"u1","signInActivity":{"lastSignInDateTime":"2026-10-19T08:00:00Z"}},
              {"id":"ghost","signInActivity":{"lastSignInDateTime":"2026-10-19T08:00:00Z"}}]}
            """)
        // Two Entra devices (a joined laptop Intune manages, a registered phone it doesn't), and an
        // Intune device with no Entra record (Intune sends an all-zero Entra ID for it).
        .On(HttpMethod.Get, "devices/delta?$select", $$"""
            {"value":[
              {"id":"e1","deviceId":"d-1","displayName":"LAPTOP-1","operatingSystem":"Windows","trustType":"AzureAd","accountEnabled":true,
               "approximateLastSignInDateTime":"2026-10-18T09:00:00Z"},
              {"id":"e2","deviceId":"d-2","displayName":"Phone","operatingSystem":"iOS","trustType":"Workplace","accountEnabled":false}],
             "@odata.deltaLink":"{{Base}}devices/delta?$deltatoken=dd1"}
            """)
        .On(HttpMethod.Get, "$deltatoken=dd1", """{"value":[],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/devices/delta?$deltatoken=dd1"}""")
        // One mail contact, on g2.
        .On(HttpMethod.Get, "contacts/delta?$select", $$"""
            {"value":[
              {"id":"c1","displayName":"Avery Quinn","givenName":"Avery","surname":"Quinn","mail":"avery@fabrikam.example","companyName":"Fabrikam",
               "phones":[{"type":"business","number":"+1 425 555 0141"},{"type":"mobile","number":null}]}],
             "@odata.deltaLink":"{{Base}}contacts/delta?$deltatoken=cd1"}
            """)
        .On(HttpMethod.Get, "$deltatoken=cd1", """{"value":[],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/contacts/delta?$deltatoken=cd1"}""")
        // One enterprise app; its publisher comes from the ordinary list.
        .On(HttpMethod.Get, "servicePrincipals/delta?$select", $$"""
            {"value":[{"id":"sp1","appId":"a1","displayName":"Payroll","accountEnabled":true,"servicePrincipalType":"Application"}],
             "@odata.deltaLink":"{{Base}}servicePrincipals/delta?$deltatoken=spd1"}
            """)
        .On(HttpMethod.Get, "$deltatoken=spd1", """{"value":[],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/servicePrincipals/delta?$deltatoken=spd1"}""")
        .On(HttpMethod.Get, "servicePrincipals?$select=id,publisherName", """{"value":[{"id":"sp1","publisherName":"Fabrikam"}]}""")
        .On(HttpMethod.Get, "deviceManagement/managedDevices?$select", """
            {"value":[
              {"id":"m1","deviceName":"LAPTOP-1","operatingSystem":"Windows","azureADDeviceId":"d-1","complianceState":"noncompliant","isEncrypted":true,
               "lastSyncDateTime":"2026-10-20T08:00:00Z","managedDeviceOwnerType":"company","userId":"u1","userDisplayName":"Ada",
               "userPrincipalName":"ada@contoso.example","serialNumber":"SN1","totalStorageSpaceInBytes":256000000000,"freeStorageSpaceInBytes":0},
              {"id":"m3","deviceName":"KIOSK","operatingSystem":"Android","azureADDeviceId":"00000000-0000-0000-0000-000000000000","complianceState":"compliant"}]}
            """)
        // A key backed up for the phone, which Intune doesn't manage: it counts as encrypted.
        .On(HttpMethod.Get, "informationProtection/bitlocker/recoveryKeys", """{"value":[{"id":"k1","deviceId":"d-2"},{"id":"k2","deviceId":"d-2"}]}""")
        .On(HttpMethod.Get, "/reports/authenticationMethods/userRegistrationDetails", """
            {"value":[{"id":"u1","isAdmin":true,"isMfaRegistered":false,"methodsRegistered":["email"],"userPreferredMethodForSecondaryAuthentication":"none"}]}
            """)
        .On(HttpMethod.Get, "getOffice365ActivationsUserDetail", """
            {"value":[{"userPrincipalName":"ada@contoso.example","displayName":"Ada","userActivationCounts":[
              {"productType":"MICROSOFT 365 APPS FOR BUSINESS","lastActivatedDate":"2026-10-12","windows":3,"mac":1,"windows10Mobile":0,"ios":1,"android":0,"activatedOnSharedComputer":false},
              {"productType":"OFFICE MOBILE APPS FOR OFFICE 365","lastActivatedDate":null,"windows":0,"mac":0,"windows10Mobile":0,"ios":2,"android":0,"activatedOnSharedComputer":false}]}]}
            """);

    static GraphClient Graph(FakeHttp http) => new(http.Client(), new FakeTokens(), delay: NoDelay.Instance);

    [Fact]
    public async Task First_sync_downloads_everyone_and_keeps_the_delta_link()
    {
        var http = FirstRun();
        var store = new MemoryEntityStore();
        var sync = new DirectorySync(Graph(http), store, now: () => Now);
        var progress = new List<string>();

        await sync.SyncAsync(new SyncProgress(progress), cancellationToken: Ct);
        var users = await new CachedTenantDirectory(store, "Contoso").GetUsersAsync(Ct);

        Assert.Equal(["Ada", "Bo", "Cy"], users.Select(u => u.DisplayName).Order().ToArray());
        var ada = users.Single(u => u.Id == "u1");
        Assert.Equal(["Microsoft 365 E3"], ada.Licenses);
        Assert.Equal(new DateTimeOffset(2026, 10, 19, 8, 0, 0, TimeSpan.Zero), ada.LastSignIn);
        // From the MFA registration report: an admin with only email registered.
        Assert.Equal((false, true), (ada.Security!.MfaRegistered, ada.Security.IsAdmin));
        Assert.Null(users.Single(u => u.Id == "u2").Security);
        // From the activation report: the busiest product counts against the limit; someone missing from it activated nothing.
        Assert.Equal((4, 2), (OfficeActivations.Computers(ada.Activations), OfficeActivations.Mobile(ada.Activations)));
        Assert.Equal(new DateOnly(2026, 10, 12), OfficeActivations.LastActivated(ada.Activations));
        Assert.Equal(0, OfficeActivations.Computers(users.Single(u => u.Id == "u2").Activations));
        Assert.Equal(4, OfficeActivations.Computers((await new CachedTenantDirectory(store, "Contoso").GetUserAsync("u1", Ct))!.Activations));
        Assert.DoesNotContain(users, u => u.Id == "ghost");
        Assert.Equal($"{Base}users/delta?$deltatoken=d1", store.GetMark(DirectorySync.Users)!.Cursor);
        Assert.Equal(Now, sync.LastSyncedAt);
        Assert.Contains("Downloading users… 3", progress);
    }

    [Fact]
    public async Task Later_syncs_fetch_only_changes_and_merge_them()
    {
        var http = FirstRun()
            .On(HttpMethod.Get, "$deltatoken=d1", $$$"""
                {"value":[
                  {"id":"u1","department":"Finance"},
                  {"id":"u2","@removed":{"reason":"deleted"}}],
                 "@odata.deltaLink":"{{{Base}}}users/delta?$deltatoken=d2"}
                """);
        var store = new MemoryEntityStore();
        var sync = new DirectorySync(Graph(http), store, now: () => Now);
        await sync.SyncAsync(cancellationToken: Ct);
        var before = http.Requests.Count;

        var changed = await sync.SyncAsync(cancellationToken: Ct);

        var users = await new CachedTenantDirectory(store, "Contoso").GetUsersAsync(Ct);
        Assert.Equal(2, changed);
        Assert.Equal(["Ada", "Cy"], users.Select(u => u.DisplayName).Order().ToArray());
        var ada = users.Single(u => u.Id == "u1");
        Assert.Equal("Finance", ada.Department);
        Assert.Equal("ada@contoso.example", ada.UserPrincipalName);
        Assert.NotNull(ada.LastSignIn);
        // Sign-in times were read under an hour ago, so the second sync skips them.
        Assert.DoesNotContain(http.Requests.Skip(before), r => r.PathAndQuery.Contains("signInActivity", StringComparison.Ordinal));
        Assert.EndsWith("$deltatoken=d2", store.GetMark(DirectorySync.Users)!.Cursor);
    }

    [Fact]
    public async Task An_expired_delta_link_starts_over_and_sweeps_out_the_departed()
    {
        var http = FirstRun()
            .On(HttpMethod.Get, "$deltatoken=old", """{"error":{"code":"syncStateNotFound","message":"expired"}}""", HttpStatusCode.Gone);
        var store = new MemoryEntityStore();
        store.Apply(DirectorySync.Users, [new EntityChange("departed", JsonNode.Parse("""{"id":"departed","displayName":"Gone"}""")!.AsObject())]);
        store.SetMark(DirectorySync.Users, new SyncMark($"{Base}users/delta?$deltatoken=old", Now.AddDays(-40)));

        await new DirectorySync(Graph(http), store, now: () => Now).SyncAsync(cancellationToken: Ct);

        var users = await new CachedTenantDirectory(store, "Contoso").GetUsersAsync(Ct);
        Assert.Equal(["u1", "u2", "u3"], users.Select(u => u.Id).Order().ToArray());
        Assert.EndsWith("$deltatoken=d1", store.GetMark(DirectorySync.Users)!.Cursor);
    }

    [Fact]
    public async Task No_access_to_sign_in_activity_is_not_an_error()
    {
        var http = new FakeHttp()
            .On(HttpMethod.Get, "users?$select=id,signInActivity", """{"error":{"code":"Authentication_RequestFromNonPremiumTenantOrB2CTenant","message":"premium"}}""", HttpStatusCode.Forbidden)
            .On(HttpMethod.Get, "/reports/authenticationMethods", """{"error":{"code":"Authentication_RequestFromNonPremiumTenantOrB2CTenant","message":"premium"}}""", HttpStatusCode.Forbidden)
            .On(HttpMethod.Get, "getOffice365ActivationsUserDetail", """{"error":{"code":"UnknownError","message":"no reports role"}}""", HttpStatusCode.Forbidden)
            .On(HttpMethod.Get, "/subscribedSkus", """{"value":[]}""")
            .On(HttpMethod.Get, "users/delta?$select", $$"""{"value":[{"id":"u1","displayName":"Ada"}],"@odata.deltaLink":"{{Base}}users/delta?$deltatoken=d1"}""")
            .On(HttpMethod.Get, "groups/delta?$select", $$"""{"value":[],"@odata.deltaLink":"{{Base}}groups/delta?$deltatoken=gd1"}""")
            .On(HttpMethod.Get, "/domains?", """{"value":[]}""")
            .On(HttpMethod.Get, "resourceProvisioningOptions", """{"value":[]}""")
            .On(HttpMethod.Get, "devices/delta?$select", $$"""{"value":[{"id":"e1","deviceId":"d-1","displayName":"LAPTOP-1","trustType":"AzureAd"}],"@odata.deltaLink":"{{Base}}devices/delta?$deltatoken=dd1"}""")
            .On(HttpMethod.Get, "deviceManagement/managedDevices", """{"error":{"code":"Forbidden","message":"no Intune role"}}""", HttpStatusCode.Forbidden)
            .On(HttpMethod.Get, "informationProtection/bitlocker/recoveryKeys", """{"error":{"code":"Forbidden","message":"no role"}}""", HttpStatusCode.Forbidden)
            .On(HttpMethod.Get, "contacts/delta", """{"error":{"code":"Authorization_RequestDenied","message":"no role"}}""", HttpStatusCode.Forbidden)
            .On(HttpMethod.Get, "servicePrincipals/delta", """{"error":{"code":"Authorization_RequestDenied","message":"no role"}}""", HttpStatusCode.Forbidden);
        var store = new MemoryEntityStore();
        var sync = new DirectorySync(Graph(http), store, now: () => Now);

        await sync.SyncAsync(cancellationToken: Ct);

        Assert.Contains(sync.Notes, n => n.StartsWith("Contacts weren't read", StringComparison.Ordinal));
        Assert.Contains(sync.Notes, n => n.StartsWith("Enterprise apps weren't read ahead", StringComparison.Ordinal));
        var ada = (await new CachedTenantDirectory(store, "Contoso").GetUsersAsync(Ct)).Single();
        Assert.Null(ada.LastSignIn);
        Assert.NotNull(store.GetMark(DirectorySync.SignIns));
        // No Intune role: devices come from Entra alone, with a note saying why.
        var device = (await new CachedTenantDirectory(store, "Contoso").GetDevicesAsync(Ct)).Single();
        Assert.Equal(("LAPTOP-1", "Entra Joined", false), (device.Name, device.JoinType, device.IsManaged));
        Assert.Contains(sync.Notes, n => n.StartsWith("Intune devices weren't read", StringComparison.Ordinal));
    }

    // ---- Devices ----------------------------------------------------------------------------

    [Fact]
    public async Task Devices_join_Entra_and_Intune_on_the_Entra_device_ID()
    {
        var store = new MemoryEntityStore();
        await new DirectorySync(Graph(FirstRun()), store, now: () => Now).SyncAsync(cancellationToken: Ct);

        var devices = await new CachedTenantDirectory(store, "Contoso").GetDevicesAsync(Ct);

        Assert.Equal(["KIOSK", "LAPTOP-1", "Phone"], devices.Select(d => d.Name).Order().ToArray());
        var laptop = devices.Single(d => d.Name == "LAPTOP-1");
        Assert.Equal(("e1", "d-1", "m1", "e1"), (laptop.Key, laptop.DeviceId, laptop.ManagedId, laptop.ObjectId));
        // Intune's word on compliance; its check-in is newer than Entra's sign-in, so it's the last seen.
        Assert.Equal((false, true, DeviceFields.Company, "Ada"), (laptop.Compliant, laptop.Encrypted, laptop.Ownership, laptop.UserName));
        Assert.Equal(new DateTimeOffset(2026, 10, 20, 8, 0, 0, TimeSpan.Zero), laptop.LastSeen);
        Assert.Null(laptop.StorageFree);
        var phone = devices.Single(d => d.Name == "Phone");
        Assert.Equal(("Registered", false, false, "iOS/iPadOS"), (phone.JoinType, phone.IsManaged, phone.Enabled, phone.Platform));
        Assert.Equal((true, true), (phone.Encrypted, phone.KeyBackedUp));
        Assert.False(laptop.KeyBackedUp);
        // Intune-only: keyed by its Intune ID, no Entra record to enable or delete.
        var kiosk = devices.Single(d => d.Name == "KIOSK");
        Assert.Equal(("intune:m3", null, "Intune Only", true), (kiosk.Key, kiosk.ObjectId, kiosk.JoinType, kiosk.Compliant));
    }

    [Fact]
    public async Task The_devices_refresh_reads_only_devices()
    {
        var http = FirstRun();
        var store = new MemoryEntityStore();
        var sync = new DirectorySync(Graph(http), store, now: () => Now);
        await sync.SyncAsync(cancellationToken: Ct);
        var before = http.Requests.Count;

        await sync.SyncDevicesAsync(cancellationToken: Ct);

        var paths = http.Requests.Skip(before).Select(r => r.PathAndQuery).ToArray();
        Assert.Equal(3, paths.Length);
        Assert.Contains(paths, p => p.Contains("$deltatoken=dd1", StringComparison.Ordinal));
        Assert.Contains(paths, p => p.Contains("deviceManagement/managedDevices", StringComparison.Ordinal));
        // Key metadata only: the key itself is never asked for.
        Assert.Contains(paths, p => p.Contains("recoveryKeys?$select=id,deviceId", StringComparison.Ordinal));
    }

    // ---- Groups -----------------------------------------------------------------------------

    [Fact]
    public async Task Groups_collect_members_spread_over_pages_and_know_their_kind()
    {
        var http = FirstRun();
        var store = new MemoryEntityStore();
        await new DirectorySync(Graph(http), store, now: () => Now).SyncAsync(cancellationToken: Ct);

        var groups =(await new CachedTenantDirectory(store, "Contoso").GetGroupsAsync(Ct)).ToDictionary(g => g.Id);

        var finance = groups["g1"];
        Assert.Equal(GroupKind.Microsoft365, finance.Kind);
        Assert.True(finance.IsTeam);
        Assert.Equal([("u1", "user"), ("u2", "user"), ("g2", "group")], finance.Members.Select(m => (m.Id, m.Type)).ToArray());
        Assert.Equal([("u1", "user")], finance.OwnerList.Select(m => (m.Id, m.Type)).ToArray());
        Assert.Equal(GroupKind.Security, groups["g2"].Kind);
        Assert.False(groups["g2"].IsTeam);
        Assert.Empty(groups["g2"].Members);
        Assert.Empty(groups["g2"].OwnerList);
        Assert.Contains(http.Requests, r => r.PathAndQuery.Contains("members,owners", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Owner_deltas_change_owners_without_touching_members()
    {
        var http = FirstRun($$$"""
            {"value":[
              {"id":"g1","owners@delta":[
                {"@odata.type":"#microsoft.graph.user","id":"u1","@removed":{"reason":"deleted"}},
                {"@odata.type":"#microsoft.graph.user","id":"u3"}]}],
             "@odata.deltaLink":"{{{Base}}}groups/delta?$deltatoken=gd2"}
            """)
            .On(HttpMethod.Get, "users/delta?$deltatoken=d1", $$"""{"value":[],"@odata.deltaLink":"{{Base}}users/delta?$deltatoken=d2"}""");
        var store = new MemoryEntityStore();
        var sync = new DirectorySync(Graph(http), store, now: () => Now);
        await sync.SyncAsync(cancellationToken: Ct);

        await sync.SyncAsync(cancellationToken: Ct);

        var finance = (await new CachedTenantDirectory(store, "Contoso").GetGroupsAsync(Ct)).Single(g => g.Id == "g1");
        Assert.Equal(["u3"], finance.OwnerList.Select(m => m.Id).ToArray());
        Assert.Equal(["u1", "u2", "g2"], finance.Members.Select(m => m.Id).ToArray());
    }

    [Fact]
    public async Task Users_synced_before_new_fields_do_one_full_pass_that_brings_them()
    {
        // A delta link from before on-premises sync and usage location were kept: changes alone would never fill them in.
        var http = FirstRun();
        var store = new MemoryEntityStore();
        store.SetMark(DirectorySync.Users, new SyncMark($"{Base}users/delta?$deltatoken=old", Now.AddDays(-1)));

        await new DirectorySync(Graph(http), store, now: () => Now).SyncAsync(cancellationToken: Ct);

        Assert.Contains(http.Requests, r => r.PathAndQuery.Contains("users/delta?$select", StringComparison.Ordinal)
            && r.PathAndQuery.Contains("onPremisesSyncEnabled", StringComparison.Ordinal));
        Assert.DoesNotContain(http.Requests, r => r.PathAndQuery.Contains("$deltatoken=old", StringComparison.Ordinal));
        Assert.EndsWith("$deltatoken=d1", store.GetMark(DirectorySync.Users)!.Cursor);
    }

    [Fact]
    public async Task Groups_synced_before_owners_existed_do_one_full_pass()
    {
        // A delta link saved under the old key knows nothing of owners: it must be ignored.
        var http = FirstRun();
        var store = new MemoryEntityStore();
        store.SetMark(DirectorySync.Groups, new SyncMark($"{Base}groups/delta?$deltatoken=gd1", Now.AddDays(-1)));

        await new DirectorySync(Graph(http), store, now: () => Now).SyncAsync(cancellationToken: Ct);

        Assert.Contains(http.Requests, r => r.PathAndQuery.Contains("groups/delta?$select", StringComparison.Ordinal));
        Assert.EndsWith("$deltatoken=gd1", store.GetMark(DirectorySync.GroupsMark)!.Cursor);
        var finance = (await new CachedTenantDirectory(store, "Contoso").GetGroupsAsync(Ct)).Single(g => g.Id == "g1");
        Assert.Single(finance.OwnerList);
    }

    [Fact]
    public async Task Group_deltas_apply_joins_and_leaves_and_removals()
    {
        var http = FirstRun($$$"""
            {"value":[
              {"id":"g1","members@delta":[
                {"@odata.type":"#microsoft.graph.user","id":"u2","@removed":{"reason":"deleted"}},
                {"@odata.type":"#microsoft.graph.device","id":"d9"}]},
              {"id":"g2","@removed":{"reason":"changed"}}],
             "@odata.deltaLink":"{{{Base}}}groups/delta?$deltatoken=gd2"}
            """)
            .On(HttpMethod.Get, "users/delta?$deltatoken=d1", $$"""{"value":[],"@odata.deltaLink":"{{Base}}users/delta?$deltatoken=d2"}""");
        var store = new MemoryEntityStore();
        var sync = new DirectorySync(Graph(http), store, now: () => Now);
        await sync.SyncAsync(cancellationToken: Ct);

        await sync.SyncAsync(cancellationToken: Ct);

        var finance = (await new CachedTenantDirectory(store, "Contoso").GetGroupsAsync(Ct)).Single();
        Assert.Equal("Finance", finance.DisplayName);
        Assert.Equal([("u1", "user"), ("g2", "group"), ("d9", "device")], finance.Members.Select(m => (m.Id, m.Type)).ToArray());
    }

    // ---- Mailboxes ----------------------------------------------------------------------------

    /// <summary>Answers each cmdlet from a table; permission cmdlets get no rows unless given.</summary>
    sealed class FakeExchange(Func<string, IReadOnlyDictionary<string, object?>?, IReadOnlyList<System.Text.Json.JsonElement>> answer) : Tenantry.Core.Exchange.ICmdletRunner
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Cmdlet, IReadOnlyList<string>? Select)> Calls { get; } = [];

        public FakeExchange(Func<IReadOnlyList<System.Text.Json.JsonElement>> mailboxes)
            : this((cmdlet, _) => cmdlet == "Get-Mailbox" ? mailboxes() : [])
        {
        }

        public Task<IReadOnlyList<System.Text.Json.JsonElement>> InvokeAsync(Tenantry.Core.Exchange.CmdletEndpoint endpoint, string cmdlet,
            IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default, IReadOnlyList<string>? select = null)
        {
            Calls.Enqueue((cmdlet, select));
            return Task.FromResult(answer(cmdlet, parameters));
        }
    }

    static IReadOnlyList<System.Text.Json.JsonElement> Rows(string json) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();

    [Fact]
    public async Task Mailbox_size_and_automatic_replies_feed_the_list_and_follow_the_settings()
    {
        // Ada: 47 GB of 50 GB with a reply on. Bo: small, no reply.
        var exchange = new FakeExchange((cmdlet, parameters) => (cmdlet, parameters is not null && parameters.TryGetValue("Identity", out var who) ? who as string : null) switch
        {
            ("Get-Mailbox", _) => Rows("""
                [
                  {"ExternalDirectoryObjectId":"u1","RecipientTypeDetails":"UserMailbox","PrimarySmtpAddress":"ada@contoso.example","ProhibitSendReceiveQuota":"50 GB (53,687,091,200 bytes)","HiddenFromAddressListsEnabled":true},
                  {"ExternalDirectoryObjectId":"u2","RecipientTypeDetails":"UserMailbox","PrimarySmtpAddress":"bo@contoso.example","ProhibitSendReceiveQuota":"50 GB (53,687,091,200 bytes)"}
                ]
                """),
            ("Get-MailboxStatistics", "ada@contoso.example") => Rows("""[{"TotalItemSize":"47 GB (50,465,865,728 bytes)","ItemCount":90000}]"""),
            ("Get-MailboxStatistics", _) => Rows("""[{"TotalItemSize":"1.2 GB (1,288,490,188 bytes)","ItemCount":1200}]"""),
            ("Get-MailboxAutoReplyConfiguration", "ada@contoso.example") => Rows("""[{"AutoReplyState":"Enabled"}]"""),
            ("Get-MailboxAutoReplyConfiguration", _) => Rows("""[{"AutoReplyState":"Disabled"}]"""),
            _ => [],
        });
        var store = new MemoryEntityStore();
        var settings = new MemorySyncSettingsStore();
        var sync = new DirectorySync(Graph(FirstRun().On(HttpMethod.Get, "groups/delta?$deltatoken=gd2", $$"""{"value":[],"@odata.deltaLink":"{{Base}}groups/delta?$deltatoken=gd2"}""").On(HttpMethod.Get, "users/delta?$deltatoken=d1",
            $$"""{"value":[],"@odata.deltaLink":"{{Base}}users/delta?$deltatoken=d1"}""")), store, exchange, () => Now, settings.Load);
        var updated = 0;
        sync.BackgroundUpdated += (_, _) => Interlocked.Increment(ref updated);
        await sync.SyncAsync(cancellationToken: Ct);
        // Sizes and replies are read in the background: the sync itself doesn't wait for them.
        await sync.BackgroundWork;
        Assert.Equal(1, updated);

        var users = (await new CachedTenantDirectory(store, "Contoso").GetUsersAsync(Ct)).ToDictionary(u => u.Id);
        Assert.True(users["u1"].Mailbox!.IsNearlyFull);
        Assert.Equal(AutoReplyState.On, users["u1"].Mailbox!.AutoReply);
        Assert.False(users["u2"].Mailbox!.IsNearlyFull);
        Assert.Equal(UserFields.NearlyFull, UserFields.All.Single(f => f.Key == UserFields.Storage).Text!(users["u1"]));
        Assert.Equal(UserFields.Hidden, UserFields.All.Single(f => f.Key == UserFields.AddressList).Text!(users["u1"]));
        Assert.Contains(sync.Areas, a => a.Name == "Automatic Replies" && a.LastSyncedAt == Now && a.Every == "Every Hour");
        Assert.Contains(sync.Areas, a => a.Name == "Mailbox Sizes" && a.LastSyncedAt == Now && a.Every == "Every 4 Hours");

        // Refresh re-reads mailboxes but leaves sizes and replies to their schedule (not due yet);
        // Settings' Check everything now reads them at once.
        var afterFirst = exchange.Calls.Count(c => c.Cmdlet == "Get-MailboxStatistics");
        await sync.SyncAsync(scope: SyncScope.Refresh, cancellationToken: Ct);
        await sync.BackgroundWork;
        Assert.Equal(afterFirst, exchange.Calls.Count(c => c.Cmdlet == "Get-MailboxStatistics"));
        await sync.SyncAsync(scope: SyncScope.Everything, cancellationToken: Ct);
        await sync.BackgroundWork;
        Assert.True(exchange.Calls.Count(c => c.Cmdlet == "Get-MailboxStatistics") > afterFirst);

        // Turned off in Settings: an Everything sync no longer reads them.
        settings.Save(settings.Load() with { MailboxDetailsMinutes = 0, MailboxSizesMinutes = 0 });
        var before = exchange.Calls.Count(c => c.Cmdlet == "Get-MailboxStatistics");
        await sync.SyncAsync(scope: SyncScope.Everything, cancellationToken: Ct);
        Assert.Equal(before, exchange.Calls.Count(c => c.Cmdlet == "Get-MailboxStatistics"));
        Assert.Equal("Off", sync.Areas.Single(a => a.Name == "Mailbox Sizes").Every);
    }

    [Fact]
    public async Task Shared_mailboxes_list_who_can_use_them_beside_the_groups()
    {
        // u2 is a shared mailbox: Ada has Full access and Send as; Cy sends on behalf (given by
        // name); an address nobody in the directory has stays as given; SELF and inherited
        // entries are not people with access.
        var exchange = new FakeExchange((cmdlet, parameters) => cmdlet switch
        {
            "Get-Mailbox" => Rows("""
                [
                  {"ExternalDirectoryObjectId":"u1","RecipientTypeDetails":"UserMailbox","PrimarySmtpAddress":"ada@contoso.example"},
                  {"ExternalDirectoryObjectId":"u2","RecipientTypeDetails":"SharedMailbox","PrimarySmtpAddress":"bo@contoso.example","GrantSendOnBehalfTo":["Cy"]}
                ]
                """),
            "Get-MailboxPermission" => Rows("""
                [
                  {"User":"NT AUTHORITY\\SELF","AccessRights":["FullAccess","ReadPermission"],"IsInherited":false,"Deny":false},
                  {"User":"ADA@contoso.example","AccessRights":["FullAccess"],"IsInherited":false,"Deny":false},
                  {"User":"admin@contoso.example","AccessRights":["FullAccess"],"IsInherited":true,"Deny":false},
                  {"User":"gone@contoso.example","AccessRights":["FullAccess"],"IsInherited":false,"Deny":false}
                ]
                """),
            "Get-RecipientPermission" => Rows("""
                [
                  {"Trustee":"NT AUTHORITY\\SELF","AccessRights":["SendAs"],"IsInherited":false,"AccessControlType":"Allow"},
                  {"Trustee":"ada@contoso.example","AccessRights":["SendAs"],"IsInherited":false,"AccessControlType":"Allow"}
                ]
                """),
            _ => [],
        });
        var store = new MemoryEntityStore();
        await new DirectorySync(Graph(FirstRun()), store, exchange, () => Now).SyncAsync(cancellationToken: Ct);
        var directory = new CachedTenantDirectory(store, "Contoso");

        var mailbox = (await directory.GetGroupsAsync(Ct)).Single(g => g.IsMailbox);

        Assert.Equal(("u2", "Bo", GroupKind.SharedMailbox), (mailbox.Id, mailbox.DisplayName, mailbox.Kind));
        var access = mailbox.Members.ToDictionary(m => m.Name ?? m.Id, m => (m.Type, m.Access));
        Assert.Equal(("user", "Full access, Send as"), access["u1"]);
        Assert.Equal(("user", "Send on behalf"), access["u3"]);
        Assert.Equal(("unresolved", "Full access"), access["gone@contoso.example"]);
        Assert.Equal(3, mailbox.Members.Count);
        // Permissions are asked for the shared mailbox only, never for a person's own.
        Assert.Equal(2, exchange.Calls.Count(c => c.Cmdlet is "Get-MailboxPermission" or "Get-RecipientPermission"));
        // And the account says what it is in the Users list.
        Assert.Equal(UserFields.SharedMailboxType, UserFields.TypeOf((await directory.GetUsersAsync(Ct)).Single(u => u.Id == "u2")));
    }

    [Fact]
    public async Task Mailboxes_join_their_users_and_forwarding_is_judged_against_the_tenants_domains()
    {
        var exchange = new FakeExchange(() => Rows("""
            [
              {"ExternalDirectoryObjectId":"u1","RecipientTypeDetails":"UserMailbox","PrimarySmtpAddress":"ada@contoso.example",
               "EmailAddresses":["SMTP:ada@contoso.example","smtp:a.l@contoso.example","SIP:ada@contoso.example"],
               "ForwardingSmtpAddress":"smtp:ada@personal.example","DeliverToMailboxAndForward":true,"ArchiveStatus":"Active"},
              {"ExternalDirectoryObjectId":"u2","RecipientTypeDetails":"SharedMailbox","PrimarySmtpAddress":"bo@contoso.example",
               "ForwardingSmtpAddress":"smtp:team@sub.contoso.example","LitigationHoldEnabled":true,"ArchiveStatus":"None"},
              {"ExternalDirectoryObjectId":"","RecipientTypeDetails":"DiscoveryMailbox"}
            ]
            """));
        var store = new MemoryEntityStore();

        await new DirectorySync(Graph(FirstRun()), store, exchange, () => Now).SyncAsync(cancellationToken: Ct);

        var users = (await new CachedTenantDirectory(store, "Contoso").GetUsersAsync(Ct)).ToDictionary(u => u.Id);
        var ada = users["u1"].Mailbox!;
        Assert.Equal("User", ada.Type);
        Assert.Equal(["a.l@contoso.example"], ada.Aliases);
        Assert.Equal(ForwardingKind.External, ada.Forwarding);
        Assert.Equal("ada@personal.example", ada.ForwardingTo);
        Assert.True(ada.KeepsCopyWhenForwarding);
        Assert.True(ada.ArchiveEnabled);
        var bo = users["u2"].Mailbox!;
        Assert.Equal("Shared", bo.Type);
        Assert.Equal(ForwardingKind.Internal, bo.Forwarding);
        Assert.True(bo.LitigationHold);
        Assert.Null(users["u3"].Mailbox);
        // Only the properties the lists use are asked for, not all 300-odd.
        Assert.Contains("ExternalDirectoryObjectId", exchange.Calls.Single(c => c.Cmdlet == "Get-Mailbox").Select!);
    }

    [Fact]
    public async Task No_exchange_role_leaves_a_note_and_the_rest_syncs()
    {
        var exchange = new FakeExchange(() => throw new Tenantry.Core.Exchange.CmdletException("Get-Mailbox", 403, "The user isn't assigned to any management roles."));
        var store = new MemoryEntityStore();
        var sync = new DirectorySync(Graph(FirstRun()), store, exchange, () => Now);

        await sync.SyncAsync(cancellationToken: Ct);

        Assert.Equal(3, store.All(DirectorySync.Users).Count);
        Assert.Contains("management roles", Assert.Single(sync.Notes));
    }

    // ---- The main window around a sync ----------------------------------------------------

    static ConnectedTenant Tenant(FakeHttp http, IEntityStore store) => new(
        "Contoso", "admin@contoso.example", new CachedTenantDirectory(store, "Contoso"),
        new TenantContext(new HashSet<string>([DirectoryRoles.GlobalAdministrator]), new HashSet<string>(), true),
        Sync: new DirectorySync(Graph(http), store, now: () => Now));

    [Fact]
    public void First_open_downloads_then_shows_the_list() => SingleThread.Run(async () =>
    {
        // One thread, like the app's UI thread: the sync's reload and the first load would
        // otherwise touch the same list from two threads at once.
        var vm = new MainViewModel(Tenant(FirstRun(), new MemoryEntityStore()), now: () => Now);
        Assert.Equal("Not downloaded yet", vm.SyncText);

        await vm.InitializeAsync(Ct);

        Assert.Equal(3, vm.Users.Rows.Count);
        Assert.False(vm.Users.IsLoading);
        Assert.Null(vm.SyncError);
        Assert.StartsWith("Updated ", vm.SyncText);
        Assert.True(vm.RefreshCommand.CanExecute(null));
    });

    [Fact]
    public void Reopening_shows_the_copy_then_applies_changes_without_losing_the_users_place() => SingleThread.Run(async () =>
    {
        var store = new MemoryEntityStore();
        var http = FirstRun()
            .On(HttpMethod.Get, "$deltatoken=d1", $$"""{"value":[{"id":"u3","displayName":"Cyrus"}],"@odata.deltaLink":"{{Base}}users/delta?$deltatoken=d2"}""");
        await new DirectorySync(Graph(http), store, now: () => Now).SyncAsync(cancellationToken: Ct);

        var vm = new MainViewModel(Tenant(http, store), now: () => Now);
        await vm.Users.LoadAsync(Ct);
        vm.Users.SearchText = "@contoso";
        vm.Users.SelectedRow = vm.Users.Rows.Single(r => ((UserSummary)r).Id == "u3");

        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal("@contoso", vm.Users.SearchText);
        var selected = Assert.IsType<UserSummary>(vm.Users.SelectedRow);
        Assert.Equal("Cyrus", selected.DisplayName);
    });

    [Fact]
    public void A_failed_first_download_says_so_in_the_list_and_the_status() => SingleThread.Run(async () =>
    {
        var http = new FakeHttp().On(HttpMethod.Get, "/subscribedSkus", """{"error":{"code":"Authorization_RequestDenied","message":"Insufficient privileges."}}""", HttpStatusCode.Forbidden);
        var vm = new MainViewModel(Tenant(http, new MemoryEntityStore()), now: () => Now);

        await vm.InitializeAsync(Ct);

        Assert.True(vm.HasSyncError);
        Assert.Equal("Couldn't update", vm.SyncText);
        Assert.Contains("Insufficient privileges", vm.Users.LoadError);
        Assert.Contains("Insufficient privileges", vm.SyncTip);
    });

    /// <summary>Collects progress synchronously (Progress&lt;T&gt; posts later, which a test can't wait for).</summary>
    sealed class SyncProgress(List<string> into) : IProgress<string>
    {
        public void Report(string value) => into.Add(value);
    }
}
