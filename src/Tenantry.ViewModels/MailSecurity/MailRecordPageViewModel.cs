using CommunityToolkit.Mvvm.ComponentModel;
using Tenantry.Core.Changes;
using Tenantry.ViewModels.Records;

namespace Tenantry.ViewModels.MailSecurity;

/// <summary>
/// A quarantined message or a block/allow entry as its own page (a tab): the same details and
/// actions as its preview, with room to read. The page owns its content and lets go when closed.
/// The area shows the item again each time it reads its list (Refresh, or after changes apply).
/// </summary>
/// <param name="Key">What the page shows ("quarantine:{identity}"), so opening it again switches to it.</param>
/// <param name="concerns">Whether an applied change is about this item.</param>
/// <param name="readSource">Reads the item's list again (the page's Refresh); the area then shows it here.</param>
public sealed partial class MailRecordPageViewModel(string key, string title, object content, Func<ChangeOp, bool>? concerns = null,
    Func<Task>? readSource = null) : TabViewModel, IDisposable, IRefreshablePage
{
    public string Key { get; } = key;

    public override string Title { get; } = title;

    /// <summary>A <see cref="QuarantinePreviewViewModel"/>, a <see cref="ListEntryPreviewViewModel"/> or the rule order.</summary>
    [ObservableProperty]
    public partial object Content { get; private set; } = content;

    public RecordFreshness Freshness { get; } = new();

    public bool Concerns(ChangeOp change) => concerns?.Invoke(change) ?? false;

    /// <summary>The item comes from its list, which the area reads again (<see cref="ReadSourceAsync"/>); nothing else here reads live.</summary>
    public Task ReloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>The page's Refresh: the list the item comes from is read again.</summary>
    public Task ReadSourceAsync() => readSource?.Invoke() ?? Task.CompletedTask;

    /// <summary>Raised when the page closes, so the area stops following it.</summary>
    public event EventHandler? Closed;

    /// <summary>Shows the item as just read.</summary>
    public void Show(object fresh)
    {
        var old = Content;
        Content = fresh;
        (old as IDisposable)?.Dispose();
    }

    public void Dispose()
    {
        (Content as IDisposable)?.Dispose();
        Closed?.Invoke(this, EventArgs.Empty);
    }
}
