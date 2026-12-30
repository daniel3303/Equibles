using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Some European reports tag per-share figures in a currency the report never uses (Wolters Kluwer's
/// FY2025 report: EPS of 5.64 as AED per share beside euro statements), so a reader shows the wrong
/// currency. When a report states its money in exactly one currency, a per-share figure in another one takes the
/// currency the page prints it in. An IFRS earnings-per-share figure takes the report's without a print too, because
/// IAS 33 states EPS in the presentation currency. A dividend or a par value can be set in any currency, so without a
/// print it stays as filed.
/// </summary>
/// <remarks>
/// A filed currency that a report for another period states its money in is never replaced: a report can tag its money
/// wrong and its per-share figures right (Schouw &amp; Co.'s FY2024 interim reports: kroner EPS beside money tagged in
/// euros). It proves nothing more, since a company can change its reporting currency.
/// </remarks>
public static class PerShareCurrency
{
    private const string PerShareSuffix = "/shares";
    private const string IfrsPrefix = "ifrs-full";

    /// <summary>The currency a per-share figure is stated in, or null when the fact is not money per share.</summary>
    public static string Of(ParsedXbrlFact fact) => Of(fact.Unit);

    /// <summary>The currency of a per-share unit, or null when the unit is not money per share.</summary>
    public static string Of(string unit) =>
        unit != null
        && unit.EndsWith(PerShareSuffix, StringComparison.Ordinal)
        && IsCurrency(unit[..^PerShareSuffix.Length])
            ? unit[..^PerShareSuffix.Length]
            : null;

    /// <summary>
    /// The one currency the report's undimensioned money facts carry, or null when they carry none or
    /// several (a report with a convenience translation states two).
    /// </summary>
    public static string ReportCurrency(IEnumerable<ParsedXbrlFact> facts) =>
        MoneyCurrencies(facts) is { Count: 1 } currencies ? currencies.Single() : null;

    /// <summary>
    /// The currencies of the report's undimensioned money facts. A fact chosen among roundings does not count, so
    /// filling it never changes the currency of a figure stored before.
    /// </summary>
    public static IReadOnlyCollection<string> MoneyCurrencies(IEnumerable<ParsedXbrlFact> facts) =>
        facts
            .Where(f => f.Dimensions.Count == 0 && !f.ChosenAmongRoundings && IsCurrency(f.Unit))
            .Select(f => f.Unit)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The per-share figures stated in a currency other than <paramref name="currency"/>.</summary>
    public static List<ParsedXbrlFact> Foreign(
        IEnumerable<ParsedXbrlFact> facts,
        string currency
    ) =>
        currency == null
            ? []
            : facts.Where(f => Of(f) is { } stated && stated != currency).ToList();

    /// <summary>
    /// The facts with each mistagged per-share figure restated, and what a previous read may have stored that this
    /// one does not, so the caller can remove those rows: a restated figure as filed, and a figure that does not take
    /// <paramref name="currency"/> as an earlier rule restated it. A figure the report also states in the currency it
    /// would take is a translation (BEWI's FY2025 EPS in euros and kroner) and stays as filed, so two values never
    /// compete for one slot. <paramref name="otherReportCurrencies"/> holds the money currencies of the issuer's
    /// reports for other periods.
    /// </summary>
    public static (List<ParsedXbrlFact> Facts, List<ParsedXbrlFact> Superseded) Correct(
        IReadOnlyList<ParsedXbrlFact> facts,
        string currency,
        IReadOnlySet<string> otherReportCurrencies
    )
    {
        var target = currency + PerShareSuffix;
        var stated = facts
            .Where(f => Of(f) != null)
            .Select(f => (Slot: Slot(f), f.Unit))
            .ToHashSet();
        // One figure is printed in several places; they are judged together, so its renderings never part ways.
        var proposals = Foreign(facts, currency)
            .GroupBy(f => (Slot: Slot(f), f.Unit))
            .Select(figure =>
                (
                    Figure: figure,
                    Unit: otherReportCurrencies.Contains(Of(figure.First()))
                    || Evidenced(figure.ToList(), currency) is not { } code
                        ? null
                        : code + PerShareSuffix
                )
            )
            .ToList();
        // Two figures of one slot filed in two currencies never end up in one: equal amounts would merge and different
        // ones cancel each other out, so both stay as filed.
        var taken = proposals
            .Where(proposal => proposal.Unit != null)
            .GroupBy(proposal => (proposal.Figure.Key.Slot, proposal.Unit))
            .Where(claims => claims.Count() == 1 && !stated.Contains(claims.Key))
            .Select(claims => claims.Key)
            .ToHashSet();
        var restated = new Dictionary<ParsedXbrlFact, ParsedXbrlFact>(
            ReferenceEqualityComparer.Instance
        );
        var superseded = new List<ParsedXbrlFact>();
        foreach (var (figure, unit) in proposals)
        {
            var slot = figure.Key.Slot;
            if (unit != null && taken.Contains((slot, unit)))
            {
                foreach (var fact in figure)
                {
                    restated.Add(fact, WithUnit(fact, unit, IsInMinorUnit(fact, figure)));
                }
                superseded.AddRange(figure);
            }
            if (!stated.Contains((slot, target)) && !taken.Contains((slot, target)))
                superseded.Add(WithUnit(figure.First(), target, false));
        }
        return (facts.Select(f => restated.GetValueOrDefault(f, f)).ToList(), superseded);
    }

    // The currency a figure takes instead of its filed one, or null when nothing shows the filed one to be wrong.
    private static string Evidenced(IReadOnlyCollection<ParsedXbrlFact> figure, string currency)
    {
        var filed = Of(figure.First());
        // A sign both currencies share (kr) tells them apart in no way.
        var prints = figure
            .Select(f => f.PrintedCurrencies)
            .Where(codes => codes.Count > 0 && !(codes.Contains(currency) && codes.Contains(filed)))
            .ToList();
        // The scale gate withholds a consolidated IFRS figure whose page counts in pence or cents while its tag does not
        // say so. It judges no other figure, so one of those stays as filed rather than take a currency at a hundred
        // times its amount.
        if (figure.Any(PerShareScale.IsPrintedInMinorUnit) && !PerShareScale.Judges(figure.First()))
            return null;
        if (prints.Count == 0)
            return IsEarningsPerShare(figure.First()) ? currency : null;
        if (prints.All(codes => codes.Contains(currency)))
            return currency;
        // A third currency (Pharos Energy's FY2023 dividend, in pence beside dollar statements).
        return
            prints.All(codes => codes.Count == 1)
            && prints.Select(codes => codes.Single()).Distinct().Take(2).ToList() is [var printed]
            && printed != filed
            ? printed
            : null;
    }

    /// <summary>The figure a fact states, whatever its unit: concept, period and dimensions.</summary>
    public static (
        string Taxonomy,
        string Tag,
        bool IsInstant,
        DateOnly Start,
        DateOnly End,
        string Dimensions
    ) Slot(ParsedXbrlFact fact) =>
        (
            fact.Taxonomy?.ToLowerInvariant(),
            fact.Tag,
            fact.IsInstant,
            fact.PeriodStart,
            fact.PeriodEnd,
            XbrlDimensionsKey.Compute(fact.Dimensions)
        );

    // The parsers emit an ISO 4217 measure as its bare upper-case code; shares and pure stay lower case.
    private static bool IsCurrency(string unit) =>
        unit is { Length: 3 } && unit.All(char.IsAsciiLetterUpper);

    // Every IFRS earnings-per-share element (basic, diluted, continuing and discontinued operations) names
    // EarningsLossPerShare in the taxonomy.
    private static bool IsEarningsPerShare(ParsedXbrlFact fact) =>
        string.Equals(fact.Taxonomy, IfrsPrefix, StringComparison.OrdinalIgnoreCase)
        && fact.Tag != null
        && fact.Tag.Contains("EarningsLossPerShare", StringComparison.Ordinal);

    // Whichever place of a figure is stored speaks for all of them: one that prints 12p leaves the amount open for each,
    // unless another's tag turned the same amount into the main unit.
    private static bool IsInMinorUnit(ParsedXbrlFact fact, IEnumerable<ParsedXbrlFact> figure)
    {
        var prints = figure.Where(f => f.Value == fact.Value && f.PrintsMinorUnit).ToList();
        return prints.Count > 0 && prints.All(PerShareScale.IsPrintedInMinorUnit);
    }

    private static ParsedXbrlFact WithUnit(ParsedXbrlFact fact, string unit, bool minorUnit) =>
        new()
        {
            ConsolidatedCik = fact.ConsolidatedCik,
            ConsolidatedLei = fact.ConsolidatedLei,
            FilerCik = fact.FilerCik,
            HasUnparsedContext = fact.HasUnparsedContext,
            Taxonomy = fact.Taxonomy,
            Tag = fact.Tag,
            Namespace = fact.Namespace,
            Unit = unit,
            Value = fact.Value,
            IsInstant = fact.IsInstant,
            PeriodStart = fact.PeriodStart,
            PeriodEnd = fact.PeriodEnd,
            Dimensions = fact.Dimensions,
            Decimals = fact.Decimals,
            ChosenAmongRoundings = fact.ChosenAmongRoundings,
            HasRestatedUnit = true,
            FiledScale = fact.FiledScale,
            FiledFormat = fact.FiledFormat,
            FiledFormatIsRegistered = fact.FiledFormatIsRegistered,
            LoneGroup = fact.LoneGroup,
            PrintedUnit = fact.PrintedUnit,
            PrintedCurrencies = fact.PrintedCurrencies,
            PrintsMinorUnit = minorUnit,
            EarlierReadValue = fact.EarlierReadValue,
        };
}
