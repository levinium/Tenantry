using System.Text.Json;
using System.Text.Json.Nodes;
using Tenantry.Core.Exchange;

namespace Tenantry.Graph;

/// <summary>
/// A distribution list's or mail-enabled security group's members as Exchange has them. Exchange
/// owns these lists; Graph shows a change only after Exchange passes it to Entra, which can take
/// minutes. Reading Exchange shows an addition or removal at once.
/// </summary>
public static class ExchangeMembers
{
    static readonly string[] Select = ["ExternalDirectoryObjectId", "RecipientType"];

    /// <summary>Whether a group, as Graph describes it, is changed through Exchange: mail-enabled, and not a Microsoft 365 group.</summary>
    public static bool IsExchangeManaged(JsonNode? group) =>
        group?["mailEnabled"]?.GetValueKind() == JsonValueKind.True
        && !(group["groupTypes"] as JsonArray ?? []).Any(t => string.Equals(t?.GetValue<string>(), "Unified", StringComparison.OrdinalIgnoreCase));

    /// <summary>The members as the local copy keeps them (object id → "user", "group", "orgContact"); null when Exchange can't say.</summary>
    /// <remarks>Members without an Entra object (rare: some on-premises recipients) are left out, as Graph leaves them out.</remarks>
    public static async Task<JsonObject?> ReadAsync(ICmdletRunner exchange, string identity, CancellationToken cancellationToken)
    {
        IReadOnlyList<JsonElement> rows;
        try
        {
            rows = await exchange.InvokeAsync(CmdletEndpoint.Exchange, "Get-DistributionGroupMember",
                new Dictionary<string, object?> { ["Identity"] = identity, ["ResultSize"] = "Unlimited" }, cancellationToken, Select);
        }
        catch (CmdletException)
        {
            return null;
        }
        return ToMap(rows);
    }

    // ---- Owners ---------------------------------------------------------------------------------
    // A list's owners are Exchange's ManagedBy. Graph never lists them (a list with six owners in
    // Exchange has none in Graph, checked live), so they're always read from Exchange. ManagedBy
    // names each owner by its Exchange Name, which for newer mailboxes is the Entra object id.

    static readonly string[] OwnerSelect = ["ManagedBy", "ExternalDirectoryObjectId"];

    /// <summary>One list's owners (object id → type); null when Exchange can't say.</summary>
    public static async Task<JsonObject?> ReadOwnersAsync(ICmdletRunner exchange, string identity, CancellationToken cancellationToken)
    {
        try
        {
            var rows = await exchange.InvokeAsync(CmdletEndpoint.Exchange, "Get-DistributionGroup",
                new Dictionary<string, object?> { ["Identity"] = identity }, cancellationToken, OwnerSelect);
            if (rows.Count == 0)
                return null;
            var names = ManagedBy(rows[0]);
            var resolved = await ResolveAsync(exchange, names, new Dictionary<string, (string, string)>(), cancellationToken);
            return OwnerMap(names, resolved);
        }
        catch (CmdletException)
        {
            return null;
        }
    }

    /// <summary>Every list's and mail-enabled security group's owners, keyed by the group's Entra object id.</summary>
    /// <param name="known">Names already known (from the mailbox read): Name → (object id, type).</param>
    public static async Task<Dictionary<string, JsonObject>> ReadAllOwnersAsync(ICmdletRunner exchange,
        IReadOnlyDictionary<string, (string Id, string Type)> known, CancellationToken cancellationToken)
    {
        var rows = await exchange.InvokeAsync(CmdletEndpoint.Exchange, "Get-DistributionGroup",
            new Dictionary<string, object?> { ["ResultSize"] = "Unlimited" }, cancellationToken, OwnerSelect);
        var lists = rows
            .Select(r => (Id: r.TryGetProperty("ExternalDirectoryObjectId", out var id) ? id.GetString() : null, Names: ManagedBy(r)))
            .Where(l => !string.IsNullOrEmpty(l.Id))
            .ToArray();
        var resolved = await ResolveAsync(exchange, lists.SelectMany(l => l.Names), known, cancellationToken);
        return lists.ToDictionary(l => l.Id!, l => OwnerMap(l.Names, resolved), StringComparer.Ordinal);
    }

    static string[] ManagedBy(JsonElement row) =>
        row.TryGetProperty("ManagedBy", out var m) && m.ValueKind == JsonValueKind.Array
            ? m.EnumerateArray().Select(v => v.GetString() ?? "").Where(v => v.Length > 0).ToArray()
            : [];

    static JsonObject OwnerMap(IEnumerable<string> names, IReadOnlyDictionary<string, (string Id, string Type)> resolved)
    {
        var map = new JsonObject();
        foreach (var name in names)
            if (resolved.TryGetValue(name, out var owner))
                map[owner.Id] = owner.Type;
        return map;
    }

    /// <summary>Owner names to object ids: from <paramref name="known"/>, else one Get-Recipient each (run several at once).</summary>
    static async Task<IReadOnlyDictionary<string, (string Id, string Type)>> ResolveAsync(ICmdletRunner exchange, IEnumerable<string> names,
        IReadOnlyDictionary<string, (string Id, string Type)> known, CancellationToken cancellationToken)
    {
        var result = new System.Collections.Concurrent.ConcurrentDictionary<string, (string Id, string Type)>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
            if (known.TryGetValue(name, out var hit))
                result[name] = hit;
            else
                unknown.Add(name);
        await Parallel.ForEachAsync(unknown, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancellationToken }, async (name, ct) =>
        {
            try
            {
                var rows = await exchange.InvokeAsync(CmdletEndpoint.Exchange, "Get-Recipient",
                    new Dictionary<string, object?> { ["Identity"] = name }, ct, Select);
                if (rows.Count > 0 && rows[0].TryGetProperty("ExternalDirectoryObjectId", out var id) && id.GetString() is { Length: > 0 } objectId)
                    result[name] = (objectId, TypeOf(rows[0].TryGetProperty("RecipientType", out var t) ? t.GetString() : null));
            }
            catch (CmdletException)
            {
                // An owner Exchange can't find any more (removed since): left out, as Exchange shows it.
            }
        });
        return result;
    }

    public static JsonObject ToMap(IEnumerable<JsonElement> rows)
    {
        var map = new JsonObject();
        foreach (var row in rows)
        {
            if (!row.TryGetProperty("ExternalDirectoryObjectId", out var id) || id.GetString() is not { Length: > 0 } objectId)
                continue;
            map[objectId] = TypeOf(row.TryGetProperty("RecipientType", out var type) ? type.GetString() : null);
        }
        return map;
    }

    /// <summary>Exchange's recipient type in Graph's words, as the sync stores members.</summary>
    public static string TypeOf(string? recipientType) => recipientType switch
    {
        null => "user",
        "MailContact" => "orgContact",
        _ when recipientType.Contains("Group", StringComparison.OrdinalIgnoreCase) => "group",
        _ => "user",
    };
}
