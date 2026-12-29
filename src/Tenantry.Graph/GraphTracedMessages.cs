using System.Text;
using System.Text.Json;
using Tenantry.Core.Directory;

namespace Tenantry.Graph;

/// <summary>
/// A traced message read from its recipient's mailbox (Graph, Mail.Read.Shared). Works only for a
/// mailbox the signed-in admin can already open; otherwise Graph refuses and the preview says so.
/// </summary>
public sealed partial class GraphUserRecords : ITracedMessageReader
{
    async Task<(string UserId, string MessageId)> FindTracedAsync(TracedMessage message, CancellationToken cancellationToken)
    {
        if (!ITracedMessageReader.CanRead(message))
            throw new InvalidOperationException("Only a message that reached the mailbox (the inbox or junk) can be opened there.");
        return await FindInMailboxAsync(message, ITracedMessageReader.NotOpenText(message.Recipient), cancellationToken);
    }

    /// <summary>A read of the message itself; a refusal here (the list read passed) means the same: no access.</summary>
    async Task<JsonElement> ReadTracedPartAsync(TracedMessage message, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await graph.GetAsync(path, cancellationToken);
        }
        catch (GraphException e) when (IsNotOpen(e))
        {
            throw new MailboxNotOpenException(message.Recipient, ITracedMessageReader.NotOpenText(message.Recipient));
        }
    }

    public async Task<MessageContent> ReadTracedAsync(TracedMessage message, CancellationToken cancellationToken = default)
    {
        var (userId, messageId) = await FindTracedAsync(message, cancellationToken);
        var item = await ReadTracedPartAsync(message, $"{Beta}users/{userId}/messages/{messageId}?$select=body,hasAttachments", cancellationToken);
        var body = item.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
        var content = body.ValueKind == JsonValueKind.Object ? Str(body, "content") ?? "" : "";
        var isHtml = body.ValueKind == JsonValueKind.Object && string.Equals(Str(body, "contentType"), "html", StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<string> attachments = [];
        if (item.TryGetProperty("hasAttachments", out var has) && has.ValueKind == JsonValueKind.True)
        {
            var list = await ReadTracedPartAsync(message, $"{Beta}users/{userId}/messages/{messageId}/attachments?$select=name", cancellationToken);
            attachments = [.. Items(list).Select(a => Str(a, "name")).OfType<string>().Where(n => n.Length > 0)];
        }
        return new MessageContent(content, isHtml, attachments);
    }

    public async Task<string> GetTracedHeadersAsync(TracedMessage message, CancellationToken cancellationToken = default)
    {
        var (userId, messageId) = await FindTracedAsync(message, cancellationToken);
        var item = await ReadTracedPartAsync(message, $"{Beta}users/{userId}/messages/{messageId}?$select=internetMessageHeaders", cancellationToken);
        var text = new StringBuilder();
        if (item.TryGetProperty("internetMessageHeaders", out var headers) && headers.ValueKind == JsonValueKind.Array)
            foreach (var h in headers.EnumerateArray())
                text.Append(Str(h, "name")).Append(": ").Append(Str(h, "value")).Append("\r\n");
        return text.ToString();
    }

    public async Task<byte[]> ExportTracedAsync(TracedMessage message, CancellationToken cancellationToken = default)
    {
        var (userId, messageId) = await FindTracedAsync(message, cancellationToken);
        using var bytes = new MemoryStream();
        try
        {
            await graph.DownloadAsync($"{Beta}users/{userId}/messages/{messageId}/$value", "https://graph.microsoft.com/.default",
                new Dictionary<string, string>(), bytes, null, cancellationToken);
        }
        catch (GraphException e) when (IsNotOpen(e))
        {
            throw new MailboxNotOpenException(message.Recipient, ITracedMessageReader.NotOpenText(message.Recipient));
        }
        return bytes.ToArray();
    }
}
