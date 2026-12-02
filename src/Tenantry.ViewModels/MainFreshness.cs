using System.Collections.Specialized;
using System.ComponentModel;
using Tenantry.Core.Changes;
using Tenantry.Core.Directory;
using Tenantry.ViewModels.Lists;
using Tenantry.ViewModels.MailSecurity;
using Tenantry.ViewModels.Records;

namespace Tenantry.ViewModels;

/// <summary>
/// Opening a record checks it against Microsoft 365 behind the page: the saved copy shows at
/// once, this re-reads the one object (Graph, and Exchange for a mailbox) into the local copy, and
/// anything that changed updates in place. A preview is checked once it has stayed on screen for a
/// moment, so arrowing down a list costs nothing; an object checked a minute ago isn't re-read
/// unless asked (the refresh button).
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>A record checked this recently isn't read again just for being reopened.</summary>
    public static TimeSpan RecheckAfter { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a preview must stay before it's checked.</summary>
    public static TimeSpan PreviewSettle { get; set; } = TimeSpan.FromMilliseconds(500);

    readonly Dictionary<string, DateTimeOffset> _lastChecked = new(StringComparer.Ordinal);
    readonly HashSet<string> _checkingRecords = new(StringComparer.Ordinal);

    IRecordRefresher? Refresher => _tenant.Sync as IRecordRefresher ?? _tenant.Directory as IRecordRefresher;

    /// <summary>Previews are checked when they settle; called once from the constructor.</summary>
    void CheckPreviewsWhenTheySettle()
    {
        foreach (var list in new[] { Users, Groups })
            list.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DataListViewModel.PreviewModel))
                    _ = CheckPreviewAsync(list);
            };
    }

    async Task CheckPreviewAsync(DataListViewModel list)
    {
        if (list.PreviewModel is not { } shown || Refresher is null)
            return;
        await Task.Delay(PreviewSettle);
        if (ReferenceEquals(list.PreviewModel, shown))
            await CheckAsync(shown, force: false);
    }

    /// <summary>Wires a page's Refresh button. User and group pages (and their previews) are made through here; every other record page is wired as its tab opens.</summary>
    T Fresh<T>(T page) where T : class
    {
        if (page is IRefreshablePage refreshable && refreshable.Freshness.CheckNow is null)
        {
            refreshable.Freshness.CheckNow = () => RefreshPageAsync(refreshable, areaToo: true);
            // Users and groups are checked as they open (CheckAsync); every other page is as current as
            // the read it was opened from, so its line (and Refresh) shows from the start.
            if (page is not (UserDetailViewModel or GroupDetailViewModel) && refreshable.Freshness.State == FreshnessState.None)
                refreshable.Freshness.UpToDate(_now());
        }
        return page;
    }

    /// <summary>After changes apply, the record pages they touch read again; called once from the constructor.</summary>
    void RefreshPagesAfterChanges()
    {
        Tabs.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Add)
                foreach (var page in e.NewItems!.OfType<object>())
                    Fresh(page);
        };
        if (_tenant.Changes is not { } pipeline)
            return;
        var notYetVisible = new List<ChangeOp>();
        pipeline.Finished += (_, finished) =>
        {
            if (finished.Result.Outcome == ChangeOutcome.AppliedNotYetVisible)
                notYetVisible.Add(finished.Change);
        };
        pipeline.Applied += (_, applied) =>
        {
            _justApplied = applied;
            // Microsoft 365 took a change but didn't show it yet: the pages it touches look again in a moment.
            if (notYetVisible.Count > 0)
            {
                _ = RefreshLaterAsync([.. notYetVisible]);
                notYetVisible.Clear();
            }
        };
    }

    IReadOnlyList<ChangeOp> _justApplied = [];

    /// <summary>
    /// After the pages have followed the local copy (which read-back already updated), the pages the
    /// changes touch read again: the record itself, and every tab and editor that reads live.
    /// </summary>
    void RefreshTouchedPages()
    {
        var applied = _justApplied;
        _justApplied = [];
        foreach (var page in OpenPages().Where(p => applied.Any(p.Concerns)))
            _ = RefreshPageAsync(page, areaToo: false);
    }

    /// <summary>How long after a change Microsoft 365 hadn't shown yet its pages are read again.</summary>
    public static TimeSpan LookAgainAfter { get; set; } = TimeSpan.FromSeconds(30);

    async Task RefreshLaterAsync(IReadOnlyList<ChangeOp> changes)
    {
        try
        {
            await Task.Delay(LookAgainAfter, _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        foreach (var page in OpenPages().Where(p => changes.Any(p.Concerns)))
            await RefreshPageAsync(page, areaToo: true);
    }

    /// <summary>Every open record page, and the user and group previews.</summary>
    IReadOnlyList<IRefreshablePage> OpenPages() =>
        [.. Tabs.OfType<IRefreshablePage>().Concat(new[] { Users.PreviewModel, Groups.PreviewModel }.OfType<IRefreshablePage>()).Distinct()];

    /// <summary>
    /// A page's Refresh: the record itself is read again (a user or group into the local copy, or
    /// the area's list it comes from), then everything the page reads live. After changes apply
    /// (<paramref name="areaToo"/> false) only the page's own reads run: read-back has already
    /// confirmed the record, and the areas read themselves again. Reading the record once more
    /// straight away could meet a Microsoft 365 copy that hasn't caught up and show the old value.
    /// </summary>
    async Task RefreshPageAsync(IRefreshablePage page, bool areaToo)
    {
        if (areaToo && page is UserDetailViewModel or GroupDetailViewModel)
        {
            await CheckAsync(page, force: true);
            return;
        }
        var freshness = page.Freshness;
        if (freshness.IsChecking)
            return;
        freshness.Start();
        try
        {
            var note = areaToo ? await ReadAreaAgainAsync(page) : null;
            await page.ReloadAsync(_lifetime.Token);
            if (note is null)
                freshness.UpToDate(_now());
            else
                freshness.Failed(note);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            freshness.Failed(Friendly.Message(e));
        }
    }

    /// <summary>Reads again the list a page's record comes from (the page follows it); a note when that couldn't be done.</summary>
    async Task<string?> ReadAreaAgainAsync(IRefreshablePage page)
    {
        switch (page)
        {
            case AppPageViewModel:
                await SecurityArea.RefreshAppsCommand.ExecuteAsync(null);
                break;
            case CaPolicyDetailViewModel:
                await SecurityArea.RefreshPoliciesCommand.ExecuteAsync(null);
                break;
            case RoleDetailViewModel:
                await SecurityArea.RefreshRolesCommand.ExecuteAsync(null);
                break;
            case EdCasePageViewModel or EdSearchPageViewModel:
                await SecurityArea.RefreshEDiscoveryCommand.ExecuteAsync(null);
                break;
            case RetentionPolicyPageViewModel or RetentionLabelPageViewModel or AdaptiveScopePageViewModel:
                await SecurityArea.RefreshRetentionCommand.ExecuteAsync(null);
                break;
            case MailRecordPageViewModel mail:
                await mail.ReadSourceAsync();
                break;
            // Contacts, sites and devices are kept in the local copy: a check for changes brings it up to date.
            case ContactDetailViewModel or SiteDetailViewModel or DeviceDetailViewModel:
                return await BringUpToDateAsync(TimeSpan.Zero);
        }
        return null;
    }

    /// <summary>Checks a user or group page against Microsoft 365 (see the class summary).</summary>
    /// <remarks>A forced check (Refresh, or after changes apply) reads the page's tabs and editors again too.</remarks>
    public Task CheckAsync(object page, bool force) => page switch
    {
        UserDetailViewModel user => CheckAsync(user.User.Id, user.Freshness, force,
            ct => Refresher!.RefreshUserAsync(user.User.Id, ct),
            async ct => await _tenant.Directory.GetUserAsync(user.User.Id, ct) is { } fresh ? RecordChanges.Between(user.User, fresh) : null,
            force ? user : null),
        GroupDetailViewModel group => CheckAsync(group.Group.Id, group.Freshness, force,
            ct => Refresher!.RefreshGroupAsync(group.Group.Id, ct),
            async ct => await _tenant.Directory.GetGroupAsync(group.Group.Id, ct) is { } fresh ? RecordChanges.Between(group.Group, fresh) : null,
            force ? group : null),
        _ => Task.CompletedTask,
    };

    /// <param name="compare">What changed, comparing the page's copy with the refreshed local copy; null when it's gone.</param>
    /// <param name="reload">The page whose live reads run alongside (a forced check), or null.</param>
    async Task CheckAsync(string id, RecordFreshness freshness, bool force, Func<CancellationToken, Task> refresh,
        Func<CancellationToken, Task<IReadOnlyList<FieldChange>?>> compare, IRefreshablePage? reload = null)
    {
        if (Refresher is null)
        {
            // The demo: nothing to check the record against, but the page's own reads still run.
            if (reload is not null)
                await reload.ReloadAsync(_lifetime.Token);
            return;
        }
        if (!force && _lastChecked.TryGetValue(id, out var at) && _now() - at < RecheckAfter)
        {
            if (freshness.State == FreshnessState.None)
                freshness.UpToDate(at);
            return;
        }
        if (!_checkingRecords.Add(id))
            return;
        freshness.Start();
        try
        {
            await Task.WhenAll(refresh(_lifetime.Token), reload?.ReloadAsync(_lifetime.Token) ?? Task.CompletedTask);
            var changes = await compare(_lifetime.Token);
            _lastChecked[id] = _now();
            if (changes is null)
            {
                freshness.Failed("it no longer exists in Microsoft 365.");
                await FollowLocalCopyAsync();
            }
            else if (changes.Count == 0)
                freshness.UpToDate(_now());
            else
            {
                // Lists and every open copy of this record re-read the local copy, then the page names what moved.
                await FollowLocalCopyAsync();
                freshness.Updated(changes, _now());
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            freshness.Failed(Friendly.Message(e));
        }
        finally
        {
            _checkingRecords.Remove(id);
        }
    }
}
