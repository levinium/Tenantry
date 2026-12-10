using System.Text.RegularExpressions;

namespace Tenantry.Core.Lists;

/// <summary>
/// Search text where an address's domain counts only when it's asked for. Most addresses in a
/// tenant share one domain, so a name that happens to sit inside it ("toso" in
/// "…@contoso.example") would match everyone. A typed word is matched anywhere in the text, but
/// the part of each address after the @ is left out unless the word itself has an @ or a dot in it
/// ("ortiz@", "@contoso", "contoso.example", or a whole address), which is how someone searching
/// for a domain or an address types it.
/// </summary>
public static partial class AddressSearch
{
    [GeneratedRegex(@"@[^\s,;<>()""']+")]
    private static partial Regex Domains();

    /// <summary>The text with every address's domain taken out (the @ is kept).</summary>
    public static string WithoutDomains(string text) => text.Contains('@') ? Domains().Replace(text, "@") : text;

    /// <summary>Whether this typed word is after an address or a domain, so domains are searched.</summary>
    public static bool WantsDomain(string word) => word.Contains('@') || word.Contains('.');

    /// <summary>Every word found: in the full text when it asks for a domain, otherwise in the text without domains.</summary>
    public static bool MatchesAll(string full, string withoutDomains, IReadOnlyList<string> words, StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        foreach (var word in words)
            if (!(WantsDomain(word) ? full : withoutDomains).Contains(word, comparison))
                return false;
        return true;
    }

    /// <summary>The same, working out the text without domains as it goes (for small lists).</summary>
    public static bool MatchesAll(string full, IReadOnlyList<string> words, StringComparison comparison = StringComparison.OrdinalIgnoreCase) =>
        MatchesAll(full, WithoutDomains(full), words, comparison);
}
