using Tenantry.Core.Cache;
using Tenantry.Core.Capabilities;
using Tenantry.Core.Changes;
using Tenantry.Core.Directory;
using Tenantry.Demo;
using Tenantry.Graph;
using Tenantry.Tests.Fakes;
using Tenantry.ViewModels;
using Tenantry.ViewModels.Records;

namespace Tenantry.Tests;

/// <summary>
/// A shared mailbox's page edits everything the Microsoft 365 admin center does: its name and
/// details (General), its mail settings incl. Sent Items and MailTip (Mail), and Delete.
/// </summary>
public sealed class SharedMailboxPageTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    sealed class Index(IReadOnlyList<UserSummary> users, IReadOnlyList<GroupSummary> groups) : IDirectoryIndex
    {
        public UserSummary? User(string id) => users.FirstOrDefault(u => u.Id == id);
        public GroupSummary? Group(string id) => groups.FirstOrDefault(g => g.Id == id);
        public IEnumerable<UserSummary> AllUsers => users;
        public IEnumerable<GroupSummary> AllGroups => groups;
    }

    sealed record Demo(DemoTenantDirectory Directory, ChangePipeline Pipeline, GroupDetailViewModel Page);

    static async Task<Demo> Open()
    {
        var directory = new DemoTenantDirectory();
        var records = new DemoUserRecords(directory);
        var pipeline = new ChangePipeline(new DemoChangeExecutor(directory, records), new ChangeLog(new MemoryEntityStore()), new MemoryTestModeStore(false), "admin");
        var groups = await directory.GetGroupsAsync(Ct);
        var users = await directory.GetUsersAsync(Ct);
        var mailbox = groups.First(g => g.Kind == GroupKind.SharedMailbox && users.Any(u => u.Id == g.Id));
        var page = new GroupDetailViewModel(mailbox, new Index(users, groups), pipeline: pipeline, canEdit: Availability.Yes,
            groupRecords: records as IGroupRecords);
        return new Demo(directory, pipeline, page);
    }

    [Fact]
    public async Task A_shared_mailbox_has_General_and_Mail_tabs_from_its_account_and_no_group_settings()
    {
        var demo = await Open();

        Assert.True(demo.Page.HasMailboxTabs);
        Assert.False(demo.Page.HasSettings);
        Assert.IsType<AccountSection>(demo.Page.MailboxGeneral);

        demo.Page.SelectedArea = GroupDetailViewModel.MailboxMailArea;
        await WaitFor(() => demo.Page.MailboxMail!.HasSettings);
    }

    [Fact]
    public async Task Sent_Items_copies_stage_and_switching_back_takes_the_change_out()
    {
        var demo = await Open();
        var mail = demo.Page.MailboxMail!;
        await mail.LoadAsync(Ct);
        var before = mail.CopySentAs;

        mail.CopySentAs = !before;
        var change = Assert.IsType<SetMailboxValue>(demo.Pipeline.Pending.Single());
        Assert.Equal("MessageCopyForSentAsEnabled", change.Parameter);
        Assert.Equal(!before, mail.CopySentAs);
        Assert.True(mail.HasSentItemsPending);

        mail.CopySentAs = before;
        Assert.Empty(demo.Pipeline.Pending);
    }

    [Fact]
    public async Task A_MailTip_over_the_limit_is_refused_and_the_same_text_takes_it_out()
    {
        var demo = await Open();
        var mail = demo.Page.MailboxMail!;
        await mail.LoadAsync(Ct);

        mail.MailTipDraft = new string('x', MailSection.MailTipLimit + 1);
        Assert.NotNull(mail.MailTipError);
        Assert.Empty(demo.Pipeline.Pending);

        mail.MailTipDraft = "Answered within one working day.";
        Assert.Null(mail.MailTipError);
        var change = Assert.IsType<SetMailboxValue>(demo.Pipeline.Pending.Single());
        Assert.Equal(("MailTip", "Answered within one working day."), (change.Parameter, change.After));

        await demo.Pipeline.ApplyAsync(cancellationToken: Ct);
        Assert.Empty(demo.Pipeline.Pending);
        await mail.ReloadAsync(Ct);
        Assert.Contains("Answered within one working day.", mail.MailTipText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delete_asks_for_the_name_can_be_undone_and_removes_the_mailbox_when_applied()
    {
        var demo = await Open();
        var mailbox = demo.Page.Group;

        demo.Page.DeleteMailboxCommand.Execute(null);
        var delete = Assert.IsType<DeleteMailbox>(demo.Pipeline.Pending.Single());
        Assert.Equal((mailbox.DisplayName, true), (delete.ConfirmPhrase, delete.IsCaution));
        Assert.True(demo.Page.HasPendingMailboxDelete);

        demo.Page.DeleteMailboxCommand.Execute(null);
        Assert.Empty(demo.Pipeline.Pending);
        Assert.False(demo.Page.HasPendingMailboxDelete);

        demo.Page.DeleteMailboxCommand.Execute(null);
        await demo.Pipeline.ApplyAsync(cancellationToken: Ct);
        Assert.DoesNotContain(await demo.Directory.GetGroupsAsync(Ct), g => g.Id == mailbox.Id);
        Assert.DoesNotContain(await demo.Directory.GetUsersAsync(Ct), u => u.Id == mailbox.Id);
    }

    [Fact]
    public async Task Deleting_a_mailbox_deletes_its_account_in_Graph_and_drops_it_from_the_local_copy()
    {
        var http = new FakeHttp().On(HttpMethod.Delete, "/users/m1", "");
        var store = new MemoryEntityStore();
        store.Apply(DirectorySync.Users, [new EntityChange("m1", new System.Text.Json.Nodes.JsonObject { ["id"] = "m1" })]);
        var executor = new GraphChangeExecutor(new GraphClient(http.Client(), new FakeTokens(), delay: NoDelay.Instance), store, NoDelay.Instance, new FakeCmdlets((_, _) => "[]"));
        var target = new ChangeTarget("mailbox", "m1", "zz-tenantry-test-shared", "zz-tenantry-test-shared@contoso.example");

        var result = await executor.ApplyAsync(new DeleteMailbox(target, "zz-tenantry-test-shared"), Ct);

        Assert.Equal(ChangeOutcome.Applied, result.Outcome);
        Assert.Single(http.Requests, r => r.Method == HttpMethod.Delete);
        Assert.Null(store.Get(DirectorySync.Users, "m1"));
    }

    static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10, Ct);
        Assert.True(condition());
    }
}
