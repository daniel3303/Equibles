using System.Net;
using System.Text;

namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>
/// A listed company's subsidiary list (Exhibit 21 of a 10-K, Exhibit 8 of a 20-F), read for
/// whether it names a subaward party. A party is listed when its reported name, or that name
/// without its legal form, appears as whole words; the form alone is too short a name to trust
/// below <see cref="MinimumBareName"/> characters.
/// </summary>
public sealed class SubsidiaryList
{
    // Measured on the subsidiary lists of 189 owners: full names and bare names of this length
    // confirmed 460 owner links, none of them a former or namesake owner.
    internal const int MinimumBareName = 6;

    private static readonly HashSet<string> LegalForms = new(StringComparer.Ordinal)
    {
        "INC",
        "INCORPORATED",
        "LLC",
        "L",
        "P",
        "C",
        "LP",
        "LLP",
        "CORP",
        "CORPORATION",
        "CO",
        "COMPANY",
        "LTD",
        "LIMITED",
        "PLC",
        "SA",
        "AG",
        "GMBH",
        "BV",
        "NV",
        "THE",
        "SE",
        "SAS",
        "SRL",
        "SPA",
        "ULC",
        "PTY",
        "DBA",
    };

    private readonly string _words;

    public SubsidiaryList(string text, DateOnly filedOn)
    {
        _words = $" {Words(text)} ";
        FiledOn = filedOn;
    }

    /// <summary>The filing date of the annual report the list came with.</summary>
    public DateOnly FiledOn { get; }

    public bool Lists(string name)
    {
        var words = Words(name);
        if (words.Length == 0)
            return false;
        if (_words.Contains($" {words} ", StringComparison.Ordinal))
            return true;
        var bare = Bare(words);
        return bare.Length >= MinimumBareName
            && _words.Contains($" {bare} ", StringComparison.Ordinal);
    }

    // Upper case words of letters and digits; "&" reads as "AND" and anything else separates words.
    internal static string Words(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var decoded = WebUtility.HtmlDecode(text).ToUpperInvariant().Replace("&", " AND ");
        var builder = new StringBuilder(decoded.Length);
        var space = true;
        foreach (var character in decoded)
        {
            if (char.IsAsciiLetterOrDigit(character))
            {
                builder.Append(character);
                space = false;
            }
            else if (!space)
            {
                builder.Append(' ');
                space = true;
            }
        }
        return builder.ToString().TrimEnd();
    }

    // The name without a trailing legal form ("INC", "LLC", ...) or a leading "THE".
    private static string Bare(string words)
    {
        var parts = words.Split(' ').ToList();
        while (parts.Count > 0 && LegalForms.Contains(parts[^1]))
            parts.RemoveAt(parts.Count - 1);
        while (parts.Count > 0 && parts[0] == "THE")
            parts.RemoveAt(0);
        return string.Join(' ', parts);
    }
}
