using Tenantry.Core.Directory;
using Tenantry.ViewModels.Editing;
using Tenantry.ViewModels.Lists;

namespace Tenantry.Tests;

/// <summary>A search that matches nothing shows nothing (and says so), never the whole list.</summary>
public sealed class NoMatchSearchTests
{
    static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static UserSummary U(string name) =>
        new(name, name, $"{name.ToLowerInvariant()}@contoso.example", $"{name.ToLowerInvariant()}@contoso.example", "IT", null,
            true, UserKind.Member, Now.AddDays(-400), Now.AddDays(-2), []);

    static readonly UserSummary[] People = [U("Ada"), U("Alan"), U("Grace")];

    [Theory]
    [InlineData("qqzzx")]
    [InlineData("ada qqzzx")]
    [InlineData("dept:nothing-like-this")]
    [InlineData("nosuch:thing")]
    [InlineData("re: budget")]
    [InlineData("\"qq zz")]
    [InlineData("qqzzx@contoso.example")]
    [InlineData("-")]
    [InlineData("ada:")]
    [InlineData("zz-tenantry-test-nobody")]
    public async Task A_list_search_with_no_match_shows_no_rows(string search)
    {
        var list = DataListViewModel.Create(UserList.Definition(() => Now), _ => Task.FromResult<IReadOnlyList<UserSummary>>(People), _ => { }, null, () => Now);
        await list.LoadAsync(Ct);

        list.SearchText = search;

        Assert.Empty(list.Rows);
    }

    // Everyone's address is at contoso.example; "Toso" is also someone's name.
    static readonly UserSummary[] WithToso = [.. People, U("Emtoso Rivera")];

    [Theory]
    [InlineData("toso", new[] { "Emtoso Rivera" })]                       // inside a name, not every address's domain
    [InlineData("riv", new[] { "Emtoso Rivera" })]                        // still matches inside words
    [InlineData("ada", new[] { "Ada" })]
    [InlineData("ada@contoso.example", new[] { "Ada" })]                  // a whole address
    [InlineData("ada@", new[] { "Ada" })]
    [InlineData("@contoso", new[] { "Ada", "Alan", "Emtoso Rivera", "Grace" })] // the domain, asked for
    [InlineData("contoso.example", new[] { "Ada", "Alan", "Emtoso Rivera", "Grace" })]
    public async Task A_domain_counts_only_when_the_search_asks_for_it(string search, string[] expected)
    {
        var list = DataListViewModel.Create(UserList.Definition(() => Now), _ => Task.FromResult<IReadOnlyList<UserSummary>>(WithToso), _ => { }, null, () => Now);
        await list.LoadAsync(Ct);

        list.SearchText = search;

        Assert.Equal(expected, list.Rows.Cast<UserSummary>().Select(u => u.DisplayName).Order());

        var picker = new PersonPicker("Add", () => WithToso.Select(PickOption.Of), _ => { });
        picker.Query = search;
        Assert.Equal(expected, picker.Results.Select(r => r.Name).Order());
    }

    [Fact]
    public void A_picker_search_with_no_match_shows_no_rows_and_says_so()
    {
        var picker = new PersonPicker("Add", () => People.Select(PickOption.Of), _ => { });
        picker.Browse();
        Assert.Equal(3, picker.Rows.Count);

        picker.Query = "qqzzx";

        Assert.Empty(picker.Results);
        Assert.Empty(picker.Rows);
        Assert.True(picker.ShowNoMatch);
    }
}
