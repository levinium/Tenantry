using Tenantry.Core.Changes;
using Tenantry.ViewModels.Records;

namespace Tenantry.ViewModels;

/// <summary>
/// A record page (or preview) with one Refresh, at the top, that reads everything it shows again.
/// The app wires the button (<see cref="RecordFreshness.CheckNow"/>): it re-reads the record itself
/// where it comes from an area's list, then calls <see cref="ReloadAsync"/>. After changes are
/// applied, every open page they <see cref="Concerns"/> reloads by itself.
/// </summary>
public interface IRefreshablePage
{
    /// <summary>The "Up to date · checked 2:14 PM" line with the Refresh button.</summary>
    RecordFreshness Freshness { get; }

    /// <summary>Whether an applied change is about what this page shows.</summary>
    bool Concerns(ChangeOp change);

    /// <summary>Reads again what the page reads live (tabs, cards, editors), as far as each has been shown.</summary>
    Task ReloadAsync(CancellationToken cancellationToken = default);
}

public static class PageSections
{
    /// <summary>Every tab reads again (those never opened read when they are).</summary>
    public static Task ReloadAsync(IEnumerable<RecordSection> sections, CancellationToken cancellationToken) =>
        Task.WhenAll(sections.Select(s => s.ReloadAsync(cancellationToken)));

    /// <summary>The change is aimed at the object, or adds or removes it somewhere.</summary>
    public static bool Names(ChangeOp change, string? id) => id is not null && (change.Target.Id == id || change.Guarded.Any(t => t.Id == id));
}
