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
