using Tenantry.Core.Cache;
using Tenantry.Core.Capabilities;
using Tenantry.Core.Changes;
using Tenantry.Core.Directory;
using Tenantry.Demo;
using Tenantry.ViewModels;
using Tenantry.ViewModels.Records;

namespace Tenantry.Tests;

/// <summary>Every record page has one Refresh that reads everything on it again, and pages follow changes as they apply.</summary>
public sealed class PageRefreshTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Applies through the demo, but reports chosen changes as not yet visible (as Microsoft 365 sometimes does).</summary>
    sealed class LaggingExecutor(IChangeExecutor inner) : IChangeExecutor
    {
        public bool Lag { get; set; }

        public async Task<ApplyResult> ApplyAsync(ChangeOp change, CancellationToken cancellationToken = default)
        {
            var result = await inner.ApplyAsync(change, cancellationToken);
            return Lag ? result with { Outcome = ChangeOutcome.AppliedNotYetVisible } : result;
        }
    }

    static async Task<(MainViewModel Vm, DemoTenantDirectory Directory, ChangePipeline Pipeline, LaggingExecutor Executor)> Demo()
    {
        var directory = new DemoTenantDirectory(userCount: 60) { CheckTakes = TimeSpan.Zero };
        var records = new DemoUserRecords(directory);
        var executor = new LaggingExecutor(new DemoChangeExecutor(directory, records));
        var pipeline = new ChangePipeline(executor, new ChangeLog(new MemoryEntityStore()), new MemoryTestModeStore(false), DemoUserRecords.Account);
        var tenant = new ConnectedTenant("Demo", DemoUserRecords.Account, directory,
            new TenantContext(new HashSet<string>([DirectoryRoles.UserAdministrator, DirectoryRoles.ExchangeAdministrator]), new HashSet<string>(["EXCHANGE_S_STANDARD"]), true),
            IsDemo: true, Changes: pipeline, Records: records);
        var vm = new MainViewModel(tenant);
        await vm.InitializeAsync(Ct);
        return (vm, directory, pipeline, executor);
    }

    /// <summary>A distribution list's page, with its Mail card read once; counts each time the card reads again.</summary>
    static async Task<(GroupDetailViewModel Page, Func<int> MailReads)> ListPage(MainViewModel vm, DemoTenantDirectory directory)
    {
        var list = (await directory.GetGroupsAsync(Ct)).First(g => g.Kind == GroupKind.Distribution);
        vm.OpenGroup(list);
        var page = vm.Tabs.OfType<GroupDetailViewModel>().Single();
        var mail = page.Settings!.Mail!;
        await mail.LoadAsync();
        var reads = 0;
        mail.PropertyChanged += (_, e) =>
        {
            // A read that finds the same settings leaves Mail equal, so count the reads starting.
            if (e.PropertyName == nameof(GroupMailEditor.IsLoading) && mail.IsLoading)
                reads++;
        };
        return (page, () => reads);
    }

    static async Task Until(Func<bool> done)
    {
        // Up to 5 s: a busy machine running every test at once can take seconds to get round to it.
        for (var i = 0; i < 500 && !done(); i++)
            await Task.Delay(10, Ct);
        Assert.True(done());
    }

    [Fact]
    public async Task Refresh_reads_the_whole_page_again_including_its_mail_settings()
    {
        var (vm, directory, _, _) = await Demo();
        var (page, mailReads) = await ListPage(vm, directory);
        await Until(() => page.Freshness.State == FreshnessState.UpToDate);

        await page.Freshness.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(1, mailReads());
        Assert.Equal(FreshnessState.UpToDate, page.Freshness.State);
    }

    [Fact]
    public async Task Applying_a_change_to_a_list_reads_its_open_page_again()
    {
        var (vm, directory, pipeline, _) = await Demo();
        var (page, mailReads) = await ListPage(vm, directory);
        var someone = (await directory.GetUsersAsync(Ct)).First(u => page.Group.Members.All(m => m.Id != u.Id));
        pipeline.Stage(new SetGroupMembership(GroupAccess.Target(page.Group), GroupAccess.Target(someone), "user", GroupRole.Member, true, false, true));

        await vm.Pending!.ApplyCommand.ExecuteAsync(null);

        await Until(() => mailReads() == 1);
        Assert.Contains(page.Group.Members, m => m.Id == someone.Id);
        Assert.Contains(page.People.Members, r => r.Name == someone.DisplayName);
    }

    [Fact]
    public async Task A_change_microsoft_365_hadnt_shown_yet_is_looked_at_again_a_moment_later()
    {
        // Longer than one read takes: at 20 ms a slow CI machine was still in the first read when
        // the second began, so the second never showed as a read starting (seen on ubuntu-latest).
        MainViewModel.LookAgainAfter = TimeSpan.FromMilliseconds(500);
        var (vm, directory, pipeline, executor) = await Demo();
        var (page, mailReads) = await ListPage(vm, directory);
        var someone = (await directory.GetUsersAsync(Ct)).First(u => page.Group.Members.All(m => m.Id != u.Id));
        executor.Lag = true;
        pipeline.Stage(new SetGroupMembership(GroupAccess.Target(page.Group), GroupAccess.Target(someone), "user", GroupRole.Member, true, false, true));

        await vm.Pending!.ApplyCommand.ExecuteAsync(null);

        // Once straight after applying, once more when Microsoft 365 has had time to catch up.
        await Until(() => mailReads() == 2);
    }

    [Fact]
    public async Task A_change_to_someone_else_leaves_the_page_alone()
    {
        var (vm, directory, pipeline, _) = await Demo();
        var (page, mailReads) = await ListPage(vm, directory);
        var other = (await directory.GetGroupsAsync(Ct)).First(g => g.Id != page.Group.Id && g.Kind == GroupKind.Distribution);
        var someone = (await directory.GetUsersAsync(Ct)).First(u => other.Members.All(m => m.Id != u.Id));
        pipeline.Stage(new SetGroupMembership(GroupAccess.Target(other), GroupAccess.Target(someone), "user", GroupRole.Member, true, false, true));

        await vm.Pending!.ApplyCommand.ExecuteAsync(null);
        await Task.Delay(50, Ct);

        Assert.Equal(0, mailReads());
    }

    [Fact]
    public async Task Pages_read_from_the_local_copy_show_refresh_from_the_start()
    {
        var (vm, directory, _, _) = await Demo();
        var contact = (await directory.GetContactsAsync(Ct)).First();

        vm.OpenContact(contact);
        var page = vm.Tabs.OfType<ContactDetailViewModel>().Single();

        Assert.Equal(FreshnessState.UpToDate, page.Freshness.State);
        await page.Freshness.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(FreshnessState.UpToDate, page.Freshness.State);
    }
}
