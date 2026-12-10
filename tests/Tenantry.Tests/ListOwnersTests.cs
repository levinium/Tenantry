using System.Text.Json.Nodes;
using Tenantry.Core.Cache;
using Tenantry.Core.Changes;
using Tenantry.Core.Directory;
using Tenantry.Graph;
using Tenantry.Tests.Fakes;
using Tenantry.ViewModels.Records;

namespace Tenantry.Tests;

/// <summary>
/// A distribution list's owners are Exchange's ManagedBy, which Graph never lists: they're read
/// from Exchange, in the sync, after a change, and on a page's Refresh.
/// </summary>
public sealed class ListOwnersTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ManagedBy names owners by Exchange Name: "ada" (an older mailbox) and a newer one named by its object id.
    const string ListRow = """[{"ExternalDirectoryObjectId":"dl1","ManagedBy":["ada","u2"]}]""";

    static FakeCmdlets Exchange(string managedBy = ListRow) => new((cmdlet, parameters) => cmdlet switch
    {
        "Get-DistributionGroup" => managedBy,
        "Get-Recipient" => parameters?["Identity"] switch
        {
            "ada" => """[{"ExternalDirectoryObjectId":"u1","RecipientType":"UserMailbox"}]""",
            "u2" => """[{"ExternalDirectoryObjectId":"u2","RecipientType":"UserMailbox"}]""",
            _ => "[]",
        },
        _ => "[]",
    });

    static MemoryEntityStore StoreWithList()
    {
        var store = new MemoryEntityStore();
        store.Apply(DirectorySync.Groups, [new EntityChange("dl1", new JsonObject
        {
            ["id"] = "dl1", ["displayName"] = "Board", ["mail"] = "board@contoso.example", ["mailEnabled"] = true, ["securityEnabled"] = false,
            ["groupTypes"] = new JsonArray(), ["owners"] = new JsonObject(),
        })]);
        return store;
    }

    [Fact]
    public async Task Every_lists_owners_come_from_Exchange_named_by_mailbox_or_looked_up()
    {
        var exchange = Exchange();
        var known = new Dictionary<string, (string Id, string Type)>(StringComparer.OrdinalIgnoreCase) { ["ada"] = ("u1", "user") };

        var owners = await ExchangeMembers.ReadAllOwnersAsync(exchange, known, Ct);

        Assert.Equal(["u1", "u2"], owners["dl1"].Select(kv => kv.Key).Order());
        // "ada" was known from the mailboxes; only the other needed a lookup.
        Assert.Single(exchange.Calls, c => c.Cmdlet == "Get-Recipient");
    }

    [Fact]
    public async Task The_list_shows_Exchanges_owners_though_Graph_has_none()
    {
        var store = StoreWithList();
        store.Apply(DirectorySync.ListOwners, [new EntityChange("dl1", new JsonObject { ["id"] = "dl1", ["owners"] = new JsonObject { ["u1"] = "user", ["u2"] = "user" } })]);
        var directory = new CachedTenantDirectory(store, "Contoso");

        var fromAll = (await directory.GetGroupsAsync(Ct)).Single(g => g.Id == "dl1");
        var single = await directory.GetGroupAsync("dl1", Ct);

        Assert.Equal(["u1", "u2"], fromAll.OwnerList.Select(o => o.Id).Order());
        Assert.Equal(["u1", "u2"], single!.OwnerList.Select(o => o.Id).Order());
    }

    [Fact]
    public async Task Adding_an_owner_is_read_back_from_Exchange_and_applied_at_once()
    {
        var store = StoreWithList();
        var executor = new GraphChangeExecutor(new GraphClient(new FakeHttp().Client(), new FakeTokens(), delay: NoDelay.Instance), store, NoDelay.Instance, Exchange());
        var list = new ChangeTarget("group", "dl1", "Board", "board@contoso.example");
        var bo = new ChangeTarget("user", "u2", "zz-tenantry-test-bo", "zz-tenantry-test-bo@contoso.example");

        var result = await executor.ApplyAsync(new SetGroupMembership(list, bo, "user", GroupRole.Owner, ExchangeManaged: true, Old: false, New: true), Ct);

        Assert.Equal(ChangeOutcome.Applied, result.Outcome);
        var owners = (await new CachedTenantDirectory(store, "Contoso").GetGroupAsync("dl1", Ct))!.OwnerList;
        Assert.Contains(owners, o => o.Id == "u2");
    }
}
