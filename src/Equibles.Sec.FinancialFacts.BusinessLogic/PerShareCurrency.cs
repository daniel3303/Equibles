using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Some European reports tag per-share figures in a currency the report never uses (Wolters Kluwer's
/// FY2025 report: EPS of 5.64 as AED per share beside euro statements), so a reader shows the wrong
/// currency. When a report states its money in exactly one currency, an IFRS earnings-per-share figure
/// takes that currency, because IAS 33 states EPS in the presentation currency; any other per-share
/// figure takes it only when no listing of the issuer trades in the stated currency, since a dividend
/// can be declared in a listing's currency.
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

    /// <summary>
    /// The one currency the report's undimensioned money facts carry, or null when they carry none or
    /// several (a report with a convenience translation states two). A fact chosen among roundings does
    /// not count, so filling it never changes the currency of a figure stored before.
    /// </summary>
    public static string ReportCurrency(IEnumerable<ParsedXbrlFact> facts)
    {
        var currencies = facts
            .Where(f => f.Dimensions.Count == 0 && !f.ChosenAmongRoundings && IsCurrency(f.Unit))
            .Select(f => f.Unit)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToList();
        return currencies.Count == 1 ? currencies[0] : null;
    }

    /// <summary>True when some per-share figure is stated in a currency other than <paramref name="currency"/>.</summary>
    public static bool HasForeign(IEnumerable<ParsedXbrlFact> facts, string currency) =>
        currency != null && facts.Any(f => ForeignCurrency(f, currency) != null);

    /// <summary>
    /// The facts with each mismatched per-share figure restated in <paramref name="currency"/>, and what a
    /// previous read may have stored that this one does not, so the caller can remove those rows: the restated
    /// figures as filed, and the figures left in another currency as an earlier rule restated them.
    /// A figure the report also states in <paramref name="currency"/> is a translation (BEWI's FY2025 EPS in
    /// euros and kroner) and stays as filed, so two values never compete for one slot.
    /// <paramref name="listingCurrencies"/> holds the trading currencies of the issuer's listings,
    /// <paramref name="otherReportCurrencies"/> the money currencies of its reports for other periods.
    /// </summary>
    public static (List<ParsedXbrlFact> Facts, List<ParsedXbrlFact> Superseded) Correct(
        IReadOnlyList<ParsedXbrlFact> facts,
        string currency,
        IReadOnlySet<string> listingCurrencies,
        IReadOnlySet<string> otherReportCurrencies
    )
    {
        var target = currency + PerShareSuffix;
        var statedInCurrency = facts
            .Where(f => string.Equals(f.Unit, target, StringComparison.Ordinal))
            .Select(Slot)
            .ToHashSet();
        var foreign = facts
            .Where(f => ForeignCurrency(f, currency) != null && !statedInCurrency.Contains(Slot(f)))
            .ToList();
        var restated = foreign
            .Where(f =>
                !otherReportCurrencies.Contains(ForeignCurrency(f, currency))
                && (
                    IsEarningsPerShare(f)
                    || !listingCurrencies.Contains(ForeignCurrency(f, currency))
                )
            )
            .ToHashSet<ParsedXbrlFact>(ReferenceEqualityComparer.Instance);
        return (
            facts.Select(f => restated.Contains(f) ? WithUnit(f, target) : f).ToList(),
            foreign.Select(f => restated.Contains(f) ? f : WithUnit(f, target)).ToList()
        );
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

    private static string ForeignCurrency(ParsedXbrlFact fact, string currency)
    {
        if (fact.Unit == null || !fact.Unit.EndsWith(PerShareSuffix, StringComparison.Ordinal))
            return null;
        var stated = fact.Unit[..^PerShareSuffix.Length];
        return IsCurrency(stated) && stated != currency ? stated : null;
    }

    // The parsers emit an ISO 4217 measure as its bare upper-case code; shares and pure stay lower case.
    private static bool IsCurrency(string unit) =>
        unit is { Length: 3 } && unit.All(char.IsAsciiLetterUpper);

    // Every IFRS earnings-per-share element (basic, diluted, continuing and discontinued operations) names
    // EarningsLossPerShare in the taxonomy.
    private static bool IsEarningsPerShare(ParsedXbrlFact fact) =>
        string.Equals(fact.Taxonomy, IfrsPrefix, StringComparison.OrdinalIgnoreCase)
        && fact.Tag != null
        && fact.Tag.Contains("EarningsLossPerShare", StringComparison.Ordinal);

    private static ParsedXbrlFact WithUnit(ParsedXbrlFact fact, string unit) =>
        new()
        {
            ConsolidatedCik = fact.ConsolidatedCik,
            ConsolidatedLei = fact.ConsolidatedLei,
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
            EarlierReadValue = fact.EarlierReadValue,
        };
}
