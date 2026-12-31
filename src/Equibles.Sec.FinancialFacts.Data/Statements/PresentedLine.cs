using System.Text.RegularExpressions;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>What a presented line measures, which decides the rows that may stand beside it.</summary>
public enum PresentedLineMeasure
{
    /// <summary>Interest expense: a row of any taxonomy whose element names interest expense.</summary>
    InterestExpense,

    /// <summary>Property, plant and equipment: the us-gaap rows that state a class of it.</summary>
    PropertyPlantAndEquipment,

    /// <summary>Non-current debt: the one debt row among the non-current liabilities.</summary>
    NoncurrentDebt,

    /// <summary>Current debt: the one debt row among the current liabilities.</summary>
    CurrentDebt,

    /// <summary>Capital expenditures: the one property or development payment among the investing cash flows.</summary>
    CapitalExpenditures,

    /// <summary>Accounts receivable: the receivables row of the current assets, named for accounts or trade.</summary>
    AccountsReceivable,
}

/// <summary>
/// A newer or combined us-gaap tag that stands in for an alias only where the filing's own statement presents it as
/// the alias's line (<see cref="AnchoredStandIn.Presented"/>). The tag alone proves nothing: Walmart's
/// <c>InterestExpenseDebt</c> (FY2025: 2,249M) leaves out the 479M of finance-lease interest on the next face row,
/// and ConocoPhillips tags <c>InterestExpenseDebt</c> in a note beside its <c>InterestAndDebtExpense</c> face line.
/// So the statement must present exactly one row of the tag, on its primary basis, and no other row of the same
/// measure beside it except a part the row totals or a total the row is part of.
/// </summary>
/// <param name="Kind">The statement that must present the line.</param>
/// <param name="Tags">The us-gaap tags that may stand in, each judged on its own.</param>
/// <param name="Measure">What the line measures.</param>
public sealed record PresentedLine(
    ReportedStatementKind Kind,
    IReadOnlyList<string> Tags,
    PresentedLineMeasure Measure
)
{
    /// <summary>How a statement holds a tag.</summary>
    public enum Presence
    {
        /// <summary>The statement presents no row of the tag.</summary>
        Absent,

        /// <summary>The statement presents the tag as the line.</summary>
        Presented,

        /// <summary>The statement holds the tag, but not as the line.</summary>
        Refused,
    }

    /// <summary>
    /// The us-gaap tags whose same-date figure, when equal, shows the line is something else: Xeriant presents its
    /// operating lease liability (30 June 2025: 3,105) under long-term debt and lease obligations.
    /// </summary>
    public IReadOnlyList<string> RefusingEqualTags { get; init; } = [];

    /// <summary>
    /// The us-gaap tags of the operating and the finance leases due with the line, in that order, for a line that may
    /// hold both and no debt (<see cref="HoldsLeasesAlone"/>).
    /// </summary>
    public (string Operating, string Finance)? LeaseTags { get; init; }

    private const string UsGaap = "us-gaap";

    /// <summary>The us-gaap tag of accounts receivable alone, with no word on when they fall due.</summary>
    public const string AccountsReceivableNet = "AccountsReceivableNet";

    // The classes of property, plant and equipment a balance sheet may state beside the line, such as oil and gas
    // properties under the full cost method (SandRidge, 2025: other property, plant and equipment of 75.649M beside
    // them). A company's own row never refuses: Alamo states its rental equipment beside its total.
    private static readonly HashSet<string> PropertyPlantAndEquipmentClasses = new(
        StringComparer.Ordinal
    )
    {
        "PropertyPlantAndEquipmentNet",
        "PropertyPlantAndEquipmentOther",
        "PropertyPlantAndEquipmentOtherNet",
        "PublicUtilitiesPropertyPlantAndEquipmentNet",
        "PublicUtilitiesPropertyPlantAndEquipmentPlantInService",
        "OilAndGasPropertyFullCostMethodNet",
        "OilAndGasPropertyFullCostMethodGross",
        "OilAndGasPropertySuccessfulEffortMethodNet",
        "OilAndGasPropertySuccessfulEffortMethodGross",
        "ProvedOilAndGasPropertySuccessfulEffortMethod",
        "UnprovedOilAndGasPropertySuccessfulEffortMethod",
        "CapitalizedCostsProvedProperties",
        "CapitalizedCostsUnprovedProperties",
        "CapitalizedCostsOfUnprovedPropertiesExcludedFromAmortizationCumulative",
        "MineralPropertiesNet",
        "MineralPropertiesGross",
        "FlightEquipmentNet",
        "FlightEquipmentGross",
        "RealEstateInvestmentPropertyNet",
    };

    /// <summary>How <paramref name="payload"/> holds <paramref name="tag"/>.</summary>
    public Presence PresenceOf(ReportedStatementPayload payload, string tag)
    {
        var rows = payload?.Rows ?? [];
        var candidates = Enumerable
            .Range(0, rows.Count)
            .Where(i => IsLine(rows[i]) && rows[i].Taxonomy == UsGaap && rows[i].Concept == tag)
            .ToList();
        if (candidates.Count == 0)
            return Presence.Absent;
        if (candidates.Count > 1)
            return Presence.Refused;
        var presented = Measure switch
        {
            PresentedLineMeasure.NoncurrentDebt => IsNoncurrentDebtLine(rows, candidates[0]),
            PresentedLineMeasure.CurrentDebt => IsCurrentDebtLine(payload, rows[candidates[0]]),
            PresentedLineMeasure.CapitalExpenditures => IsCapitalExpendituresLine(
                rows,
                candidates[0]
            ),
            PresentedLineMeasure.AccountsReceivable => IsAccountsReceivableLine(
                rows,
                candidates[0]
            ),
            _ => !HasStrayLine(
                rows,
                candidates[0],
                rows.Count,
                IsOfMeasure,
                i => rows[i].IsTotal && i > candidates[0]
            ),
        };
        return presented ? Presence.Presented : Presence.Refused;
    }

    /// <summary>
    /// True when <paramref name="payload"/>'s row of <paramref name="tag"/> shows <paramref name="fact"/>: a column
    /// ending on the fact's date holds its figure, at the column's scale (else <paramref name="scale"/>, the
    /// statement's) and either sign, as a statement may print an expense in parentheses. A figure the filing states
    /// only in a note, for a date its statement has no column for, is never the line's: Chevron's 2025 10-K tags its
    /// property at 31 December 2023 beside a balance sheet of 2025 and 2024.
    /// </summary>
    public static bool Shows(
        ReportedStatementPayload payload,
        string tag,
        FinancialFact fact,
        long scale
    )
    {
        if (payload == null)
            return false;
        var row = payload.Rows.FirstOrDefault(r =>
            IsLine(r) && r.Taxonomy == UsGaap && r.Concept == tag
        );
        if (row == null)
            return false;
        for (var i = 0; i < Math.Min(row.Values.Count, payload.Columns.Count); i++)
        {
            var column = payload.Columns[i];
            var unit = column.Scale ?? scale;
            if (
                column.PeriodEnd == fact.PeriodEnd
                && row.Values[i] is { } shown
                && Math.Abs(Math.Abs(shown) * unit - Math.Abs(fact.Value)) * 2 <= unit
            )
                return true;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="presented"/> less each figure equal to one of <paramref name="refusing"/>, the facts of
    /// <see cref="RefusingEqualTags"/>, for the same issuer, date and unit. A figure within <paramref name="precision"/> of
    /// one is equal to it, since the statement rounds it to its scale while the note may not: Utah Medical's balance
    /// sheet prints a lease line of 225 thousand beside an operating lease liability tagged at 226 thousand
    /// (31 December 2025). Without a precision only an exact figure is equal.
    /// </summary>
    public static List<FinancialFact> WithoutEqualFigures(
        IEnumerable<FinancialFact> presented,
        IEnumerable<FinancialFact> refusing,
        Func<FinancialFact, decimal> precision = null
    )
    {
        var taken = refusing.ToLookup(f => (f.EquityIssuerId, f.PeriodEnd, f.Unit), f => f.Value);
        return presented
            .Where(f =>
            {
                var within = precision?.Invoke(f) ?? 0;
                return !taken[(f.EquityIssuerId, f.PeriodEnd, f.Unit)]
                    .Any(value => Math.Abs(value - f.Value) <= within);
            })
            .ToList();
    }

    /// <summary>
    /// True when the row of <paramref name="tag"/> is labelled with leases of any kind and its <paramref name="value"/>
    /// is the date's operating plus finance leases (<paramref name="leasesOf"/> a tag): AtriCure's "current maturities
    /// of debt and leases" (31 December 2023: 2.533M) is 1.447M and 1.086M of them. Without that label the sum is
    /// chance: BorgWarner's notes payable (31 December 2020: 49M beside 47M and 2M), Bruker's debt and finance leases
    /// (31 December 2022: 18.7M beside 16.4M and 2.4M).
    /// </summary>
    public bool HoldsLeasesAlone(
        ReportedStatementPayload payload,
        string tag,
        decimal value,
        Func<string, IEnumerable<decimal>> leasesOf,
        decimal precision
    ) =>
        LeaseTags is var (operating, finance)
        && payload.Rows.Any(row =>
            IsLine(row)
            && row.Taxonomy == UsGaap
            && row.Concept == tag
            && ReportedParts.NamesLeasesOfAnyKind(row.Label)
        )
        && leasesOf(operating)
            .Where(amount => amount > 0m)
            .Any(amount =>
                leasesOf(finance).Any(other => Math.Abs(value - (amount + other)) <= precision)
            );

    /// <summary>
    /// The smallest amount <paramref name="payload"/> prints: its <paramref name="scale"/> over the most decimals its
    /// figures show, so two figures within it may be one figure rounded twice. Utah Medical prints whole thousands
    /// (225 and 226 are one unit apart); Unisys prints millions to one decimal, so its 47.3M of long-term debt is no
    /// rounding of its 47.9M of operating leases (30 June 2020).
    /// </summary>
    public static decimal PrintedUnit(ReportedStatementPayload payload, long scale)
    {
        var decimals = (payload?.Rows ?? [])
            .SelectMany(row => row.Values)
            .Select(value => value is { } figure ? Decimals(figure) : 0)
            .DefaultIfEmpty(0)
            .Max();
        var unit = (decimal)scale;
        for (var i = 0; i < decimals; i++)
            unit /= 10m;
        return unit;
    }

    // The decimals a value shows once its trailing zeros go: the payload stores 4668 as 4668.0.
    private static int Decimals(decimal value) =>
        (decimal.GetBits(value / 1.000000000000000000000000000000000m)[3] >> 16) & 0xFF;

    private static readonly HashSet<string> FinanceLeaseRows =
    [
        "FinanceLeaseLiability",
        "FinanceLeaseLiabilityCurrent",
        "FinanceLeaseLiabilityNoncurrent",
    ];

    /// <summary>
    /// The us-gaap concept of the one borrowing row <paramref name="payload"/> states in <paramref name="section"/>, or
    /// null where it states none or several: Marriott's balance sheet states long-term debt only in its line combined
    /// with finance lease obligations (31 December 2025: 14,995M). A finance lease row beside it is no
    /// borrowing (Carriage Services, 31 December 2025: long-term debt of 528.3M above 9.3M of finance leases); a line
    /// combined with leases is still judged as the only debt row (<see cref="PresenceOf"/>).
    /// </summary>
    public static string DebtConcept(
        ReportedStatementPayload payload,
        BalanceSheetDebtSection section
    )
    {
        var debtRows = SectionRows(payload, section)
            .Where(row => IsBorrowing(row) && HasNonzeroValue(row))
            .ToList();
        return debtRows.Count == 1 ? debtRows[0].Concept : null;
    }

    /// <summary>
    /// The whole debt <paramref name="payload"/> presents in <paramref name="section"/> on <paramref name="date"/>, in
    /// <paramref name="unit"/> (<paramref name="scale"/> is the statement's, for a column that states none), and the
    /// smallest amount the statement prints: the one borrowing row with a balance in that date's column, or zero where
    /// the rows only state zero there. Several balances give null, as one of several lines is never the whole: Kraft's
    /// current debt is 291M of borrowings and 636M of maturities (30 June 2010). So does a balance on a company's own
    /// row, which may be debt under any name: Janel states its line of credit (8.8M) beside 1.0M of maturities
    /// (31 December 2019). A row tagged below zero states its size.
    /// </summary>
    public static (decimal Value, decimal Precision)? DebtOn(
        ReportedStatementPayload payload,
        BalanceSheetDebtSection section,
        DateOnly date,
        string unit,
        long scale
    )
    {
        if (payload == null)
            return null;
        var at = payload.Columns.FindIndex(c => c.PeriodEnd == date && c.Currency == unit);
        if (at < 0)
            return null;
        var stated = SectionRows(payload, section)
            .Where(row => at < row.Values.Count && row.Values[at] != null)
            .Select(row => (Row: row, Value: row.Values[at].Value))
            .ToList();
        var borrowings = stated.Where(s => IsBorrowing(s.Row)).Select(s => s.Value).ToList();
        var balances = borrowings.Where(value => value != 0m).ToList();
        if (
            borrowings.Count == 0
            || balances.Count > 1
            || stated.Any(s => s.Row.Taxonomy != UsGaap && s.Value != 0m)
        )
            return null;
        var columnScale = payload.Columns[at].Scale ?? scale;
        return (
            Math.Abs(balances.SingleOrDefault()) * columnScale,
            PrintedUnit(payload, columnScale)
        );
    }

    // The rows of one section of a classified balance sheet; none where the sheet lacks the totals that bound it.
    private static List<ReportedStatementRow> SectionRows(
        ReportedStatementPayload payload,
        BalanceSheetDebtSection section
    )
    {
        var rows = payload?.Rows ?? [];
        var current = rows.FindIndex(row => IsUsGaap(row, "LiabilitiesCurrent"));
        if (current < 0)
            return [];
        var (start, end) =
            section == BalanceSheetDebtSection.Current
                ? (rows.FindIndex(0, current, row => IsUsGaap(row, "Assets")), current)
                : (current, rows.FindIndex(current + 1, IsLiabilitiesTotal));
        return start < 0 || end < 0 ? [] : rows.GetRange(start + 1, end - start - 1);
    }

    // A us-gaap debt row other than a finance lease.
    private static bool IsBorrowing(ReportedStatementRow row) =>
        IsDebtConcept(row) && !FinanceLeaseRows.Contains(row.Concept);

    // Another row of the measure beside the line, among the rows before end, unless the line totals it (it sits above
    // the line, under the same section header: American Airlines' flight equipment above its total property and
    // equipment) or it totals the line (totalsLine: it comes after it). Vroom's interest on corporate debt sits under an
    // interest total stated above it, so it is a part, never the whole.
    private static bool HasStrayLine(
        List<ReportedStatementRow> rows,
        int at,
        int end,
        Func<ReportedStatementRow, bool> isOfMeasure,
        Func<int, bool> totalsLine
    )
    {
        var line = rows[at];
        for (var i = 0; i < end; i++)
        {
            var row = rows[i];
            if (i == at || !IsLine(row) || !isOfMeasure(row) || !HasNonzeroValue(row))
                continue;
            var partOfLine =
                line.IsTotal
                && !row.IsTotal
                && i < at
                && !Enumerable.Range(i + 1, at - i - 1).Any(k => rows[k].IsAbstract);
            if (!partOfLine && !totalsLine(i))
                return true;
        }
        return false;
    }

    private bool IsOfMeasure(ReportedStatementRow row) =>
        row.Concept != null
        && Measure switch
        {
            // Interest rows only refuse, so a company's own element counts: Walmart states its finance-lease
            // interest under its own tag.
            PresentedLineMeasure.InterestExpense => row.Concept.Contains(
                "InterestExpense",
                StringComparison.Ordinal
            ) || row.Concept.Contains("InterestAndDebtExpense", StringComparison.Ordinal),
            PresentedLineMeasure.PropertyPlantAndEquipment => row.Taxonomy == UsGaap
                && PropertyPlantAndEquipmentClasses.Contains(row.Concept),
            _ => false,
        };

    // The line stands among the non-current liabilities, after current liabilities and before total liabilities, as
    // their one debt row: a second debt row there means the line holds only part of the debt, or none of it.
    private static bool IsNoncurrentDebtLine(List<ReportedStatementRow> rows, int at)
    {
        var start = rows.FindLastIndex(at, row => IsUsGaap(row, "LiabilitiesCurrent"));
        if (start < 0)
            return false;
        var end = rows.FindIndex(start + 1, IsLiabilitiesTotal);
        if (end < at)
            return false;
        for (var i = start + 1; i < end; i++)
        {
            if (i != at && IsDebtRow(rows[i]))
                return false;
        }
        return true;
    }

    // The line names a borrowing and is the only one among the current liabilities, whether the others carry a us-gaap
    // tag (Generac's 44.8M of short-term borrowings beside 3.4M of maturities, 30 September 2020) or the company's own
    // (Group 1's floor plan notes). Watsco's line of the tag is its lease liabilities (30 September 2026: 124.4M).
    private static bool IsCurrentDebtLine(
        ReportedStatementPayload payload,
        ReportedStatementRow line
    )
    {
        var rows = SectionRows(payload, BalanceSheetDebtSection.Current);
        return rows.Contains(line)
            && ReportedParts.IsDebtName(line.Label)
            && !rows.Any(row =>
                row != line
                && (
                    IsDebtRow(row)
                    || (
                        row.Taxonomy != UsGaap
                        && IsLine(row)
                        && HasNonzeroValue(row)
                        && ReportedParts.IsDebtName($"{row.Concept} {row.Label}")
                    )
                )
            );
    }

    // The line is named for accounts or trade receivables, or is a bare "Receivables". Among current assets no other
    // row may name them (WEX's securitized pool, Metech's related-party row), while notes, taxes or unbilled revenue
    // beside it are lines of their own. A sheet with no current assets total (REITs, lenders, asset managers) says less
    // about which receivables are trade, so there any other receivable, note or loan but a tax refund refuses the line,
    // a later total of them included, and a bare "Receivables" under a combined tag may be loans or rents.
    private static bool IsAccountsReceivableLine(List<ReportedStatementRow> rows, int at)
    {
        var line = rows[at];
        var isBare = ReceivablesLabel.IsBare(line.Label);
        if (!isBare && !ReceivablesLabel.IsLine(line.Label))
            return false;
        var current = rows.FindIndex(row => IsUsGaap(row, "AssetsCurrent"));
        if (current >= 0)
            return at < current
                && !HasStrayLine(
                    rows,
                    at,
                    current,
                    row => ReceivablesLabel.NamesAccounts(row.Label),
                    i => IsTotalOfLine(rows, at, i)
                );
        var assets = rows.FindIndex(row => IsUsGaap(row, "Assets"));
        return at < assets
            && (!isBare || line.Concept == AccountsReceivableNet)
            && !HasStrayLine(
                rows,
                at,
                assets,
                row => ReceivablesLabel.NamesLending(row.Label),
                _ => false
            );
    }

    // A total after the line, in the same section, that is no smaller in any column both state: a total of some other
    // receivables, such as a securitized pool's, can stand there too.
    private static bool IsTotalOfLine(List<ReportedStatementRow> rows, int at, int i) =>
        rows[i].IsTotal
        && i > at
        && !Enumerable.Range(at + 1, i - at - 1).Any(k => rows[k].IsAbstract)
        && !rows[at].Values.Zip(rows[i].Values).Any(pair => pair.Second < pair.First);

    private static readonly Regex NamesCapitalExpenditures = new(
        "capital expenditure|(propert|plant|fixed asset).*equipment|equipment.*propert|fixed asset",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    private static readonly Regex NamesInvestedProperty = new(
        "propert|equipment|capital exp|improvement|productive|capitali[sz]ed|real estate|building|construction|develop"
            + "|fixed asset|plant|land\\b|software|machinery|vessel|aircraft|oil|mineral|rental",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    private static readonly Regex NamesReceipt = new(
        "proceed|sale|dispos|insurance|reimburse|held.for.sale",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    // The line stands among the investing cash flows under a name of all capital expenditures, with no other payment
    // for property or development beside it, zero or not: property companies state recurring improvements beside what
    // they buy and build, so a narrower name or a second line means it is a part.
    private static bool IsCapitalExpendituresLine(List<ReportedStatementRow> rows, int at)
    {
        var start = rows.FindIndex(row =>
            IsCashFlowTotal(row, "NetCashProvidedByUsedInOperatingActivities")
        );
        var end = rows.FindLastIndex(row =>
            IsCashFlowTotal(row, "NetCashProvidedByUsedInInvestingActivities")
        );
        return start >= 0
            && start < at
            && at < end
            && NamesCapitalExpenditures.IsMatch(rows[at].Label ?? "")
            && !Enumerable
                .Range(start + 1, end - start - 1)
                .Any(i =>
                    i != at
                    && IsLine(rows[i])
                    && $"{rows[i].Concept} {rows[i].Label}" is var name
                    && NamesInvestedProperty.IsMatch(name)
                    && !NamesReceipt.IsMatch(name)
                );
    }

    // Continuing operations' totals share the prefix.
    private static bool IsCashFlowTotal(ReportedStatementRow row, string prefix) =>
        IsLine(row)
        && row.Taxonomy == UsGaap
        && row.Concept?.StartsWith(prefix, StringComparison.Ordinal) == true;

    private static bool IsDebtRow(ReportedStatementRow row) =>
        IsDebtConcept(row) && HasNonzeroValue(row);

    private static bool IsDebtConcept(ReportedStatementRow row) =>
        IsLine(row)
        && row.Taxonomy == UsGaap
        && BalanceSheetDebtConcepts.Debt.Contains(row.Concept ?? "");

    private static bool IsLiabilitiesTotal(ReportedStatementRow row) =>
        IsUsGaap(row, "Liabilities") || IsUsGaap(row, "LiabilitiesAndStockholdersEquity");

    private static bool IsUsGaap(ReportedStatementRow row, string concept) =>
        row.Taxonomy == UsGaap && row.Concept == concept && row.PresentationContext == null;

    // A line of the statement's primary basis, with a figure: a member-qualified row states one segment or class.
    private static bool IsLine(ReportedStatementRow row) =>
        row.PresentationContext == null && !row.IsAbstract && row.Values.Any(v => v != null);

    private static bool HasNonzeroValue(ReportedStatementRow row) =>
        row.Values.Any(v => v is { } value && value != 0m);
}
