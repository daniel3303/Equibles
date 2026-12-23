using System.Security.Cryptography;
using System.Text;

namespace Equibles.Integrations.Sec.Models;

/// <summary>The exact CIKs, forms and inclusive filing dates for an archive run.</summary>
public sealed record SecArchiveSelection(
    IReadOnlyCollection<string> Ciks,
    IReadOnlyCollection<string> Forms,
    DateOnly FiledFrom,
    DateOnly FiledThrough
)
{
    /// <summary>
    /// The meaning of the filters below. Raise it when <see cref="Matches"/> starts to answer
    /// differently: progress recorded under another version is then refused, never continued.
    /// </summary>
    public const int CurrentFilterVersion = 1;

    /// <summary>
    /// Item codes by exact form name, each form selected when its listing states any of its codes.
    /// A form that is not a key here has no item restriction.
    /// </summary>
    public IReadOnlyDictionary<
        string,
        IReadOnlyCollection<string>
    > RequiredItemsByForm { get; init; }

    public int FilterVersion { get; init; } = CurrentFilterVersion;

    /// <summary>
    /// The same selection in its one comparable shape: ten-digit CIKs, and every list distinct and
    /// in ordinal order. Throws when the selection could not select anything as written.
    /// </summary>
    public SecArchiveSelection Normalize()
    {
        ArgumentNullException.ThrowIfNull(Ciks);
        ArgumentNullException.ThrowIfNull(Forms);
        if (FilterVersion != CurrentFilterVersion)
            throw new ArgumentException("SEC archive selection uses another filter version");

        var ciks = Distinct(Ciks.Select(SecEdgarClient.ValidateSubmissionsCik));
        var forms = Distinct(Forms);
        if (ciks.Length == 0 || forms.Length == 0 || forms.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("SEC archive selection requires CIKs and forms");
        if (FiledFrom > FiledThrough)
            throw new ArgumentException("SEC archive filing dates are reversed");

        return this with
        {
            Ciks = ciks,
            Forms = forms,
            RequiredItemsByForm = NormalizeItems(forms),
        };
    }

    /// <summary>The one reading of a listing row against this selection's dates, forms and items.</summary>
    public SecArchiveMatch Matches(SecSubmissionFiling filing)
    {
        ArgumentNullException.ThrowIfNull(filing);
        if (filing.FilingDate < FiledFrom || filing.FilingDate > FiledThrough)
            return SecArchiveMatch.OutsideWindow;
        var hasForm = !string.IsNullOrWhiteSpace(filing.Form);
        if (hasForm && !Forms.Contains(filing.Form, StringComparer.Ordinal))
            return SecArchiveMatch.ExcludedForm;
        if (!filing.FilingDate.HasValue || !hasForm)
            return SecArchiveMatch.UnknownDateOrForm;
        if (SecEdgarClient.CanonicalArchiveAccession(filing.AccessionNumber) == null)
            return SecArchiveMatch.InvalidAccession;
        if (RequiredItemsByForm?.TryGetValue(filing.Form, out var required) != true)
            return SecArchiveMatch.Selected;

        var stated = (filing.Items ?? "").Split(',', StringSplitOptions.TrimEntries);
        if (!stated.All(IsItemCode))
            return SecArchiveMatch.UnknownItems;
        return stated.Any(item => required.Contains(item, StringComparer.Ordinal))
            ? SecArchiveMatch.Selected
            : SecArchiveMatch.ExcludedItem;
    }

    /// <summary>True when both select the same filings under the same filter version.</summary>
    public bool SelectsSame(SecArchiveSelection other) =>
        other != null
        && FilterVersion == other.FilterVersion
        && Normalize().Identity() == other.Normalize().Identity();

    /// <summary>A stable SHA-256 of everything the selection restricts, for durable identities.</summary>
    public string Digest() =>
        Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(Normalize().Identity()))
        );

    // Form names and item codes hold no line break, so no two selections share a text.
    private string Identity()
    {
        var text = new StringBuilder();
        text.Append(FormattableString.Invariant($"v{FilterVersion}\n"));
        text.Append(FormattableString.Invariant($"{FiledFrom:yyyy-MM-dd}\n"));
        text.Append(FormattableString.Invariant($"{FiledThrough:yyyy-MM-dd}\n"));
        foreach (var cik in Ciks)
            text.Append("cik ").Append(cik).Append('\n');
        foreach (var form in Forms)
        {
            text.Append("form ").Append(form).Append('\n');
            if (RequiredItemsByForm?.TryGetValue(form, out var items) != true)
                continue;
            foreach (var item in items)
                text.Append("item ").Append(item).Append('\n');
        }
        return text.ToString();
    }

    private Dictionary<string, IReadOnlyCollection<string>> NormalizeItems(string[] forms)
    {
        if (RequiredItemsByForm is not { Count: > 0 })
            return null;

        var restrictions = new Dictionary<string, IReadOnlyCollection<string>>(
            StringComparer.Ordinal
        );
        foreach (var (form, codes) in RequiredItemsByForm)
        {
            var items = Distinct((codes ?? []).Select(code => code?.Trim()));
            if (!forms.Contains(form, StringComparer.Ordinal))
                throw new ArgumentException($"Item codes restrict an unselected form: {form}");
            if (items.Length == 0 || !items.All(IsItemCode))
                throw new ArgumentException($"Invalid item codes for form {form}");
            restrictions[form] = items;
        }
        return restrictions;
    }

    private static string[] Distinct(IEnumerable<string> values) =>
        values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    // "5.02", or the single number Form 8-K used before August 2004.
    private static bool IsItemCode(string code)
    {
        var parts = code?.Split('.');
        return parts is { Length: 1 or 2 }
            && parts[0] is { Length: 1 or 2 }
            && parts[0].All(char.IsAsciiDigit)
            && (parts.Length == 1 || (parts[1].Length == 2 && parts[1].All(char.IsAsciiDigit)));
    }
}
