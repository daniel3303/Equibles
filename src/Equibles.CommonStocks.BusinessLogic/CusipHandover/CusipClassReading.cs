using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// The class of security a number is, from the issuer's 12(b) titles and from the titles 13F filers
/// give it. <see cref="ListedSecurityType.Unknown"/> is unread.
/// </summary>
public sealed partial record CusipClassReading(
    ListedSecurityType Kind,
    string Letter,
    bool IsAmericanDepositary,
    CusipClassSource Source,
    bool Disputed = false
)
{
    // Below five filers one stray title decides the share. Between the two limits the filers do not
    // agree, so their titles say nothing.
    public const int MinimumFilers = 5;
    private const double CommonAtMostOther = 0.1;
    private const double OtherAtLeast = 0.5;
    private const double LetterAtLeast = 0.5;

    private static readonly CusipClassReading Unread = new(
        ListedSecurityType.Unknown,
        string.Empty,
        false,
        CusipClassSource.None
    );

    /// <summary>
    /// The whole class or series, for <see cref="CusipClassKey"/> alone: empty when the titles name none,
    /// null when they do not tell.
    /// </summary>
    public string Designator { get; init; }

    /// <summary>
    /// Whether it is a depositary receipt; null when the titles do not tell, which
    /// <see cref="IsAmericanDepositary"/> gives as false.
    /// </summary>
    public bool? IsDepositary { get; init; }

    public bool IsRead => !Disputed && Kind != ListedSecurityType.Unknown;

    public bool IsCommon => !Disputed && Kind == ListedSecurityType.CommonShares;

    /// <summary>Filers write UNIT for partnership shares and for blank-check units alike.</summary>
    public bool IsUnitFromFilersOnly =>
        !Disputed && Kind == ListedSecurityType.Units && Source == CusipClassSource.Filers;

    /// <summary>
    /// Reads a number through the given symbol first, then the other symbols it traded under, newest
    /// first. Two sources that disagree on whether it is common make the reading disputed.
    /// </summary>
    public static CusipClassReading Read(
        CusipHandoverEvidence evidence,
        string cusip,
        string symbol = null
    )
    {
        var registered = Registered(evidence, cusip, symbol);
        var titles = evidence.FiledTitles[cusip].ToList();
        var filed = FiledKind(titles);
        if (
            filed == ListedSecurityType.Units
            && registered?.Kind == ListedSecurityType.CommonShares
        )
            filed = ListedSecurityType.CommonShares;

        if (registered == null)
            return filed == ListedSecurityType.Unknown
                ? Unread with
                {
                    Letter = FiledLetter(titles),
                }
                : new(filed, FiledLetter(titles), false, CusipClassSource.Filers)
                {
                    Designator = FiledDesignator(titles, filed),
                    IsDepositary = FiledDepositary(titles, filed),
                };
        if (
            filed != ListedSecurityType.Unknown
            && (registered.Kind == ListedSecurityType.CommonShares)
                != (filed == ListedSecurityType.CommonShares)
        )
            return new(
                ListedSecurityType.Unknown,
                string.Empty,
                false,
                CusipClassSource.Both,
                Disputed: true
            );
        if (registered.Letter.Length > 0)
            return registered;
        var letter = FiledLetter(titles);
        return registered with
        {
            Letter = letter,
            Designator =
                registered.Designator == string.Empty && letter.Length > 0
                    ? FiledDesignator(titles, registered.Kind)
                    : registered.Designator,
        };
    }

    /// <summary>The reading of the issuer's 12(b) titles alone; null when none of them reads.</summary>
    public static CusipClassReading Registered(
        CusipHandoverEvidence evidence,
        string cusip,
        string symbol = null
    )
    {
        var symbols = evidence
            .Archive.OfCusip(cusip)
            .OrderByDescending(span => span.Last)
            .Select(span => span.Symbol);
        if (symbol != null)
            symbols = symbols.Prepend(symbol);
        return symbols
            .Select(candidate => OfSymbol(evidence, candidate))
            .FirstOrDefault(reading => reading.IsRead);
    }

    /// <summary>The reading of one symbol's own 12(b) title.</summary>
    public static CusipClassReading OfSymbol(CusipHandoverEvidence evidence, string symbol)
    {
        if (!evidence.Registrations.TryGetValue(symbol, out var registration))
            return Unread;
        var kind = registration.Kind switch
        {
            ListedSecurityType.Other => ListedSecurityType.Unknown,
            ListedSecurityType.Units when !IsBundle(evidence, registration.Title) =>
                ListedSecurityType.CommonShares,
            _ => registration.Kind,
        };
        var letter = TitleLetter().Match(registration.Title);
        return new(
            kind,
            letter.Success ? letter.Groups["letter"].Value.ToUpperInvariant() : string.Empty,
            registration.IsAmericanDepositary,
            CusipClassSource.Registration
        )
        {
            Designator = ClassDesignator.OfTitle(registration.Title, kind),
            IsDepositary = registration.IsAmericanDepositary
                ? true
                : ClassDesignator.IsReceipt(registration.Title),
        };
    }

    /// <summary>The class letters filers state on common titles, with the filers behind each.</summary>
    public static IEnumerable<(string Letter, int Holders)> FiledLetters(
        IEnumerable<FiledTitleCount> titles
    ) =>
        titles
            .Where(title => FiledClassTitle.Kind(title.Title) == ListedSecurityType.CommonShares)
            .GroupBy(title => FiledClassTitle.Letter(title.Title))
            .Select(group => (group.Key, group.Sum(title => title.Holders)))
            .OrderByDescending(entry => entry.Item2)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal);

    /// <summary>The kind, the letter and the source, as stored; null when the class is unread.</summary>
    public string Describe()
    {
        if (!IsRead && !Disputed)
            return null;
        var source = Source switch
        {
            CusipClassSource.Registration => "12b",
            CusipClassSource.Filers => "filers",
            CusipClassSource.SameNumber => "same number",
            CusipClassSource.OwnershipFilings => "13D/G",
            _ => "both",
        };
        var kind = Disputed
            ? "disputed"
            : Kind switch
            {
                ListedSecurityType.CommonShares => "common",
                ListedSecurityType.PreferredShares => "preferred",
                ListedSecurityType.DebtSecurities => "debt",
                ListedSecurityType.Warrants => "warrant",
                ListedSecurityType.Rights => "right",
                ListedSecurityType.Units => "unit",
                _ => Kind.ToString(),
            };
        return Letter.Length == 0 ? $"{kind} ({source})" : $"{kind} {Letter} ({source})";
    }

    // "Common units" of a partnership or trust are its equity. A unit that bundles a share with a
    // warrant or a right says so, or is registered as plain "Units" beside that warrant or right.
    private static bool IsBundle(CusipHandoverEvidence evidence, string title) =>
        Bundle().IsMatch(title)
        || PlainUnits().IsMatch(title.TrimStart())
            && evidence.Registrations.Values.Any(other =>
                other.Kind is ListedSecurityType.Warrants or ListedSecurityType.Rights
            );

    private static ListedSecurityType FiledKind(IEnumerable<FiledTitleCount> titles)
    {
        var kinds = titles
            .Select(title => (Kind: FiledClassTitle.Kind(title.Title), title.Holders))
            .Where(entry => entry.Kind != ListedSecurityType.Unknown)
            .GroupBy(entry => entry.Kind)
            .Select(group => (Kind: group.Key, Holders: group.Sum(entry => entry.Holders)))
            .ToList();
        var total = kinds.Sum(entry => entry.Holders);
        if (total < MinimumFilers)
            return ListedSecurityType.Unknown;
        var others = kinds
            .Where(entry => entry.Kind != ListedSecurityType.CommonShares)
            .OrderByDescending(entry => entry.Holders)
            .ThenBy(entry => entry.Kind)
            .ToList();
        var share = (double)others.Sum(entry => entry.Holders) / total;
        return share <= CommonAtMostOther ? ListedSecurityType.CommonShares
            : share >= OtherAtLeast ? others[0].Kind
            : ListedSecurityType.Unknown;
    }

    private static string FiledDesignator(
        IEnumerable<FiledTitleCount> titles,
        ListedSecurityType kind
    ) =>
        ClassDesignator.OfFiledTitles(
            titles.Where(title => FiledClassTitle.Kind(title.Title) == kind),
            MinimumFilers
        );

    private static bool? FiledDepositary(
        IEnumerable<FiledTitleCount> titles,
        ListedSecurityType kind
    )
    {
        var stated = titles
            .Where(title => FiledClassTitle.Kind(title.Title) == kind)
            .ToLookup(
                title => ClassDesignator.MentionsReceipt(title.Title),
                title => title.Holders
            );
        var share = (double)stated[true].Sum() / (stated[true].Sum() + stated[false].Sum());
        return share <= CommonAtMostOther ? false
            : share >= 1 - CommonAtMostOther ? true
            : null;
    }

    private static string FiledLetter(IEnumerable<FiledTitleCount> titles)
    {
        var letters = FiledLetters(titles).ToList();
        var total = letters.Sum(entry => entry.Holders);
        var top = letters.FirstOrDefault(entry => entry.Letter.Length > 0);
        return
            total >= MinimumFilers
            && top.Letter != null
            && (double)top.Holders / total >= LetterAtLeast
            ? top.Letter
            : string.Empty;
    }

    [GeneratedRegex(
        @"consist|compris|\bone\b.*\b(?:warrant|right)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Bundle();

    [GeneratedRegex(@"^(?:new )?units?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlainUnits();

    [GeneratedRegex(
        @"\b(?:class|series) (?<letter>[a-z0-9](?:-[0-9])?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex TitleLetter();
}
