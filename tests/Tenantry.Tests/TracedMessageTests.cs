using Tenantry.Core.Cache;
using Tenantry.Core.Directory;
using Tenantry.Graph;
using Tenantry.Tests.Fakes;
using Tenantry.ViewModels.MailSecurity;

namespace Tenantry.Tests;

/// <summary>Viewing a traced message from the recipient's mailbox: what Graph is asked, and what the preview shows.</summary>
public sealed class TracedMessageTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static TracedMessage Traced(string status, string id = "t-1") =>
        new(id, DateTimeOffset.UtcNow, "x@mail.example", "pat@contoso.example", "Your invoice", status, 1000, "<m1@mail.example>");

    static FakeHttp Found() => new FakeHttp()
        .On(HttpMethod.Get, "messages/AAMk1=/attachments", """{"value":[{"name":"invoice.pdf"},{"name":"logo.png"}]}""")
        .On(HttpMethod.Get, "messages/AAMk1=/$value", _ => new HttpResponseMessage { Content = new ByteArrayContent("From: x@mail.example\r\n\r\nHi"u8.ToArray()) })
        .On(HttpMethod.Get, "messages/AAMk1=?$select=body", """{"body":{"contentType":"html","content":"<p>Hi Pat</p>"},"hasAttachments":true}""")
        .On(HttpMethod.Get, "messages/AAMk1=?$select=internetMessageHeaders",
            """{"internetMessageHeaders":[{"name":"Authentication-Results","value":"spf=pass"},{"name":"Subject","value":"Your invoice"}]}""")
        .On(HttpMethod.Get, "users/u1/messages?$filter=", """{"value":[{"id":"AAMk1="}]}""")
        .On(HttpMethod.Get, "users?$filter=", """{"value":[{"id":"u1"}]}""");

    static GraphUserRecords Records(FakeHttp http) =>
        new(new GraphClient(http.Client(), new FakeTokens(), delay: NoDelay.Instance), new MemoryEntityStore(), new FakeCmdlets((_, _) => "[]"));

    [Fact]
    public async Task A_delivered_message_is_read_from_the_recipients_mailbox()
    {
        var records = Records(Found());

        var content = await records.ReadTracedAsync(Traced("Delivered"), Ct);
        var headers = await records.GetTracedHeadersAsync(Traced("Delivered"), Ct);
        var eml = await records.ExportTracedAsync(Traced("FilteredAsSpam"), Ct);

        Assert.Equal(("<p>Hi Pat</p>", true), (content.Body, content.IsHtml));
        Assert.Equal(["invoice.pdf", "logo.png"], content.Attachments);
        Assert.Equal("Authentication-Results: spf=pass\r\nSubject: Your invoice\r\n", headers);
        Assert.Equal("From: x@mail.example\r\n\r\nHi", System.Text.Encoding.UTF8.GetString(eml));
    }

    [Fact]
    public async Task A_mailbox_the_admin_cant_open_says_so_in_words_about_viewing()
    {
        var http = new FakeHttp()
            .On(HttpMethod.Get, "messages/AAMk1=?$select=body", """{"error":{"code":"ErrorAccessDenied","message":"Access is denied."}}""", System.Net.HttpStatusCode.Forbidden)
            .On(HttpMethod.Get, "users/u1/messages?$filter=", """{"value":[{"id":"AAMk1="}]}""")
            .On(HttpMethod.Get, "users?$filter=", """{"value":[{"id":"u1"}]}""");

        var e = await Assert.ThrowsAsync<MailboxNotOpenException>(() => Records(http).ReadTracedAsync(Traced("Delivered"), Ct));

        Assert.Equal("pat@contoso.example", e.Mailbox);
        Assert.Contains("can't show this message", e.Message);
    }

    [Theory]
    [InlineData("Delivered", true)]
    [InlineData("FilteredAsSpam", true)]
    [InlineData("Quarantined", false)]
    [InlineData("Failed", false)]
    public void Only_mail_that_reached_the_mailbox_offers_a_look(string status, bool offered) =>
        Assert.Equal(offered, new TracePreviewViewModel(Traced(status), new Reader()).HasLook);

    [Fact]
    public async Task No_access_shows_one_note_instead_of_the_buttons()
    {
        var preview = new TracePreviewViewModel(Traced("Delivered", "closed"), new Reader());

        await preview.Look!.ShowMessageCommand.ExecuteAsync(null);

        Assert.True(preview.Look.IsNotOpen);
        Assert.False(preview.Look.CanLook);
        Assert.Null(preview.Look.BodyError);
        Assert.Contains("Full Access", preview.Look.NotOpen);
    }

    [Fact]
    public async Task An_open_mailbox_shows_the_text_plainly_with_its_attachments()
    {
        var preview = new TracePreviewViewModel(Traced("Delivered"), new Reader());

        await preview.Look!.ShowMessageCommand.ExecuteAsync(null);
        await preview.Look.ShowHeadersCommand.ExecuteAsync(null);

        Assert.Equal("Hi Pat", preview.Look.Body);
        Assert.Equal("Attachments: invoice.pdf", preview.Look.AttachmentsText);
        Assert.Contains(preview.Look.Verdicts, v => v.Check.Contains("SPF", StringComparison.Ordinal));
    }

    /// <summary>Message trace's records with a mailbox reader: "closed" stands for a mailbox the admin can't open.</summary>
    sealed class Reader : IMailSecurity, ITracedMessageReader
    {
        static void Check(TracedMessage m)
        {
            if (m.TraceId == "closed")
                throw new MailboxNotOpenException(m.Recipient, ITracedMessageReader.NotOpenText(m.Recipient));
        }

        public Task<MessageContent> ReadTracedAsync(TracedMessage message, CancellationToken cancellationToken = default)
        {
            Check(message);
            return Task.FromResult(new MessageContent("<p>Hi Pat</p>", true, ["invoice.pdf"]));
        }

        public Task<string> GetTracedHeadersAsync(TracedMessage message, CancellationToken cancellationToken = default)
        {
            Check(message);
            return Task.FromResult("Authentication-Results: spf=pass (sender IP is 203.0.113.1) smtp.mailfrom=mail.example; dkim=pass; dmarc=pass\r\n");
        }

        public Task<byte[]> ExportTracedAsync(TracedMessage message, CancellationToken cancellationToken = default) => Task.FromResult(Array.Empty<byte>());

        public Task<IReadOnlyList<QuarantinedMessage>> GetQuarantineAsync(int days, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<QuarantinePreview> PreviewQuarantinedAsync(string identity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<QuarantinedMessage?> GetQuarantinedAsync(string identity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> GetQuarantineHeadersAsync(string identity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> ExportQuarantinedAsync(string identity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TracedMessage>> TraceAsync(TraceSearch search, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TraceEvent>> TraceDetailAsync(TracedMessage message, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TraceEvent>>([]);
        public Task<IReadOnlyList<TraceReport>> GetTraceReportsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TraceReport> StartTraceReportAsync(TraceReportRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CancelTraceReportAsync(string jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ListEntry>> GetListEntriesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<MailFlowRule>> GetRulesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Tenantry.Core.MailFlow.RuleDraft> GetRuleDraftAsync(string identity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
