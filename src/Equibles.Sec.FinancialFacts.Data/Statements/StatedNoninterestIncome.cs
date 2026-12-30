using System.Globalization;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The total of noninterest income a bank's own income statement prints under that name and tags as operating income:
/// Banner's 10-Q for June 2022 labels 27.173 million "Total non-interest income" and tags it
/// <c>OperatingIncomeLoss</c>. The label names the line, never the tag, and the statement has to close around it in
/// every column: its components add up to it, net interest income less the provision printed beside it is the line
/// above its heading, and that line plus the total less the costs is income before tax.
/// </summary>
internal static class StatedNoninterestIncome
{
    private const string UsGaap = "us-gaap";
    private const string Heading = "noninterestincome";
    private const string TotalLabel = "totalnoninterestincome";

    /// <summary>One column of the statement in whole currency units, with the tags its provision and pre-tax income carry.</summary>
    public sealed record Column(
        DateOnly End,
        int Months,
        decimal NetInterest,
        string ProvisionTag,
        decimal Provision,
        decimal AfterProvision,
        decimal Total,
        decimal Costs,
        string PretaxTag,
        decimal Pretax
    );

    /// <summary>The statement's columns; none unless every one of them closes, since one that does not disproves the reading.</summary>
    public static List<Column> Read(ReportedStatementPayload payload, string currency, long scale)
    {
        if (
            payload is not { Columns.Count: > 0 }
            || scale <= 0
            || !CurrencyUnits.IsCurrency(currency)
        )
            return [];
        var rows = payload.Rows;
        var net = Only(rows, NetInterest);
        var provision = Only(rows, Provision);
        var after = Only(rows, AfterProvision);
        var total = TotalLine(rows);
        var costs = Only(rows, Costs);
        var pretax = Only(rows, [.. Pretax, DomesticPretax]);
        if (
            net < 0
            || provision <= net
            || !NamesFullProvision(rows[provision])
            || after <= provision
            || total <= after
            || costs <= total
            || pretax <= costs
            || !IsHeading(rows[after + 1])
            || rows.FindIndex(after + 2, total - after - 2, row => row.IsAbstract) >= 0
            // A segment's or a member's own line among them leaves none of them the company's for certain.
            || rows.Exists(net, pretax, row => row.PresentationContext != null)
            || StatesAnotherTotal(rows, after, total)
        )
            return [];

        var columns = new List<Column>();
        for (var at = 0; at < payload.Columns.Count; at++)
        {
            var header = payload.Columns[at];
            if (
                header.IsInstant
                || header.PeriodEnd is not { } end
                || header.Currency != currency
                || header.Scale != scale
                || Months(header.Duration) is not { } months
                || columns.Exists(c => (c.End, c.Months) == (end, months))
                || Value(rows[net], at) is not { } interest
                || Value(rows[provision], at) is not { } provided
                || Value(rows[after], at) is not { } left
                || Value(rows[total], at) is not { } other
                || Value(rows[costs], at) is not { } spent
                || Value(rows[pretax], at) is not { } earned
                || interest - provided != left
                || left + other - spent != earned
                || !AddsUp(rows.GetRange(after + 2, total - after - 2), at, other)
            )
                return [];
            columns.Add(
                new(
                    end,
                    months,
                    interest * scale,
                    rows[provision].Concept,
                    provided * scale,
                    left * scale,
                    other * scale,
                    spent * scale,
                    rows[pretax].Concept,
                    earned * scale
                )
            );
        }
        return columns;
    }

    /// <summary>
    /// Whether the components add up to the total. A subtotal closes the deeper lines right above it and stands for
    /// them from there on, so no line counts beside the subtotal that holds it.
    /// </summary>
    private static bool AddsUp(List<ReportedStatementRow> components, int column, decimal total)
    {
        var open = new Stack<(int Depth, decimal Value)>();
        foreach (var row in components)
        {
            if (Value(row, column) is not { } value)
                return false;
            var (parts, sum) = (0, 0m);
            while (open.TryPeek(out var above) && above.Depth > row.Depth)
            {
                parts++;
                sum += open.Pop().Value;
            }
            // A subtotal that holds nothing deeper, or a deeper line no subtotal closes, could be counted twice.
            if (row.IsTotal ? parts < 2 || sum != value : parts > 0)
                return false;
            open.Push((row.Depth, value));
        }
        return open.Count > 1 && open.Sum(line => line.Value) == total;
    }

    // The one line whose name holds "total noninterest income", which must be the whole name.
    private static int TotalLine(List<ReportedStatementRow> rows)
    {
        var at = rows.FindIndex(NamesTotal);
        return
            at >= 0
            && rows.FindLastIndex(NamesTotal) == at
            && at == Only(rows, BankStatedTotals.TotalTag)
            && rows[at].IsTotal
            && Letters(rows[at].Label) == TotalLabel
            ? at
            : -1;

        static bool NamesTotal(ReportedStatementRow row)
        {
            var label = Letters(row.Label);
            return label.Contains(Heading, StringComparison.Ordinal)
                && label.Contains("total", StringComparison.Ordinal);
        }
    }

    // A statement that tags noninterest income, or states a revenue total of its own, has another answer.
    private static bool StatesAnotherTotal(List<ReportedStatementRow> rows, int after, int total)
    {
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var revenue);
        return rows.Where((row, at) => !row.IsAbstract && (at <= after || at >= total))
                .Any(row =>
                    row.IsTotal && Letters(row.Label).Contains("revenue", StringComparison.Ordinal)
                    || row.Taxonomy == UsGaap && revenue.Any(line => line.Tag == row.Concept)
                ) || rows.Exists(row => row.Taxonomy == UsGaap && row.Concept == Noninterest);
    }

    private static bool IsHeading(ReportedStatementRow row) =>
        row.IsAbstract && Letters(row.Label) == Heading;

    // Older reports call their full provision loan losses. A narrower printed qualifier can
    // share the arithmetic without stating that provision and does not qualify.
    private static bool NamesFullProvision(ReportedStatementRow row) =>
        Letters(row.Label)
            is "provisionforcreditlosses"
                or "recaptureprovisionforcreditlosses"
                or "provisionrecaptureforcreditlosses"
                or "recaptureofprovisionforcreditlosses"
                or "provisionforloanleaseandotherlosses"
        || row.Concept == "ProvisionForLoanAndLeaseLosses"
            && Letters(row.Label) is "provisionforloanlosses" or "provisionforloanandleaselosses";

    // The one line under any of the tags, whatever its basis; -1 where there is none, or two.
    private static int Only(List<ReportedStatementRow> rows, params string[] tags)
    {
        var at = rows.FindIndex(IsLine);
        return at >= 0 && rows.FindLastIndex(IsLine) == at ? at : -1;

        bool IsLine(ReportedStatementRow row) =>
            !row.IsAbstract && row.Taxonomy == UsGaap && tags.Contains(row.Concept);
    }

    private static decimal? Value(ReportedStatementRow row, int column) =>
        column < row.Values.Count ? row.Values[column] : null;

    private static string Letters(string label) =>
        string.Concat((label ?? "").Where(char.IsLetter)).ToLowerInvariant();

    // "3 Months Ended"
    internal static int? Months(string duration) =>
        duration?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            is [var count, "Months", "Ended"]
        && int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var months)
            ? months
            : null;

    private static bool Exists(
        this List<ReportedStatementRow> rows,
        int first,
        int last,
        Predicate<ReportedStatementRow> match
    ) => rows.FindIndex(first, last - first + 1, match) >= 0;
}
