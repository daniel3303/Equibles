using System.Text;
using Equibles.Core.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Mcp.Models;
using Equibles.Mcp.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.InsiderTrading.Mcp.Totals;

// What a GetInsiderTransactions answer states above its rows: how many transactions of each type match, and what the
// open-market purchases and sales among them add up to. Shares are as filed, so they are only added within one day, which
// no split divides; a window states value alone. Buys and sells are never added across insiders.
internal sealed record InsiderTransactionTotals(
    IReadOnlyList<InsiderTypeTotal> Types,
    IReadOnlyList<InsiderDayTotal> Days
)
{
    private const int DayLines = 10;
    private const int InsiderLines = 10;

    private const string Narrow =
        "narrow with fromDate/toDate, insiderName or transactionType to see them.";

    public int Matching => Types.Sum(t => t.Transactions);

    // One statement counts every match and sums the trades: finding related owners' copies costs far more than the
    // grouping, so a count of its own would nearly double the work. A trade's group also names its insider, day and
    // security; every other row's leaves them empty and stands for one insider's transactions of one type.
    public static async Task<InsiderTransactionTotals> Read(IQueryable<InsiderTransaction> matching)
    {
        var groups = await matching
            .Select(t => new
            {
                Transaction = t,
                Insider = t.InsiderOwner.Name,
                IsTrade = t.SecurityKind == InsiderSecurityKind.NonDerivative
                    && (
                        t.TransactionCode == TransactionCode.Purchase
                        || t.TransactionCode == TransactionCode.Sale
                    ),
                IsPriced = t.IsPriceValid != false && t.PricePerShare > 0,
            })
            .GroupBy(r => new
            {
                r.Transaction.InsiderOwnerId,
                r.Transaction.TransactionCode,
                r.Transaction.SecurityKind,
                // In the key because an aggregate over a joined name reruns per group.
                Insider = r.IsTrade ? r.Insider : null,
                Date = r.IsTrade ? (DateOnly?)r.Transaction.TransactionDate : null,
                SecurityTitle = r.IsTrade ? r.Transaction.SecurityTitle : null,
            })
            .Select(g => new
            {
                g.Key,
                Prints = g.Count(),
                PricedPrints = g.Count(r => r.IsPriced),
                Shares = g.Sum(r => (decimal)r.Transaction.Shares),
                PricedShares = g.Sum(r => r.IsPriced ? (decimal)r.Transaction.Shares : 0m),
                // Postgres sums exactly, to more digits than one .NET decimal reads back, so the
                // whole dollars and the rest come apart; both read one sum, computed once.
                WholeDollars = Math.Truncate(
                    g.Sum(r => r.IsPriced ? r.Transaction.Shares * r.Transaction.PricePerShare : 0m)
                ),
                Fraction = g.Sum(r =>
                    r.IsPriced ? r.Transaction.Shares * r.Transaction.PricePerShare : 0m
                ) % 1m,
                PlanChecked = g.Count(r => r.Transaction.IsRule10b5One == true),
                PlanNotChecked = g.Count(r => r.Transaction.IsRule10b5One == false),
            })
            .ToListAsync();

        var types = groups
            .GroupBy(g => (g.Key.TransactionCode, g.Key.SecurityKind))
            .Select(type => new InsiderTypeTotal(
                type.Key.TransactionCode,
                type.Key.SecurityKind,
                type.Sum(g => g.Prints),
                type.Sum(g => g.PricedPrints),
                type.Select(g => g.Key.InsiderOwnerId).Distinct().Count(),
                ExactDollars.Sum(type.Select(g => ExactDollars.From(g.WholeDollars, g.Fraction)))
            ))
            .ToList();
        var days = groups
            .Where(g => g.Key.Date != null)
            .Select(g => new InsiderDayTotal(
                g.Key.InsiderOwnerId,
                g.Key.Insider,
                g.Key.Date.Value,
                g.Key.TransactionCode,
                g.Key.SecurityTitle,
                g.Prints,
                g.PricedPrints,
                g.Shares,
                g.PricedShares,
                ExactDollars.From(g.WholeDollars, g.Fraction),
                g.PlanChecked,
                g.PlanNotChecked
            ))
            .ToList();
        return new InsiderTransactionTotals(types, days);
    }

    // Lines rather than tables: the answer's one table stays its rows.
    public void AppendTo(StringBuilder answer)
    {
        AppendTypes(answer);
        if (Days.Count == 0)
            return;

        // A sentence, not a heading: the two lists below carry their own, and either follows it directly.
        answer.AppendLine();
        answer.AppendLine(
            "The Buy and Sell totals below also cover every matching transaction (non-derivative securities; a print without a valid price counts as a print but not in value or average)."
        );
        AppendDays(answer);
        AppendInsiders(answer);
    }

    private void AppendTypes(StringBuilder answer)
    {
        if (Types.Count == 0)
            return;

        answer.AppendLine();
        answer.AppendLine(
            "Each type over every matching transaction, not only this page, all insiders together (value as filed; no share total: shares are as filed, before any later split; apart from Buy and Sell, a transaction that related owners each report counts once for each):"
        );
        foreach (
            var type in Types
                .OrderByDescending(t => t.IsOpenMarket)
                .ThenByDescending(t => t.Transactions)
                .ThenBy(t => t.Code)
                .ThenBy(t => t.Kind)
        )
        {
            var security = type.Kind switch
            {
                InsiderSecurityKind.NonDerivative => "",
                InsiderSecurityKind.Derivative => ", derivative securities",
                _ => ", security kind unknown",
            };
            var value = type switch
            {
                { IsOpenMarket: true } => "value per insider below",
                { Priced: 0 } => "none with a valid price",
                _ when type.Priced == type.Transactions => Dollars(type.Value),
                _ =>
                    $"{Dollars(type.Value)} for the {McpFormat.WholeNumber(type.Priced)} with a valid price",
            };
            answer.AppendLine(
                $"- {InsiderTransactionTypeLabel.InList(type.Code)}{security}: {Count(type.Transactions, "transaction")}, {Count(type.Insiders, "insider")}, {value}"
            );
        }
    }

    private void AppendDays(StringBuilder answer)
    {
        var days = Days.Where(d => d.Prints > 1)
            .OrderByDescending(d => d.Date)
            .ThenByDescending(d => d.Value.Units)
            .ThenBy(d => d.Insider, StringComparer.Ordinal)
            .ThenBy(d => d.InsiderOwnerId)
            .ThenBy(d => d.Code)
            .ThenBy(d => d.SecurityTitle, StringComparer.Ordinal)
            .ToList();
        if (days.Count == 0)
            return;

        answer.AppendLine();
        answer.AppendLine(
            "Days with several prints, holdings combined. 10b5-1 counts prints by their filing's one plan checkbox, which does not say which prints a plan covers:"
        );
        foreach (var day in days.Take(DayLines))
        {
            var security = MarkdownTable.EscapeCell(
                day.SecurityTitle,
                InsiderSecurityKind.NonDerivative.NameForHumans()
            );
            var average =
                day.PricedShares > 0
                    ? $", average ${McpFormat.Invariant(day.Value.PerShare(day.PricedShares), "#,##0.00##")}"
                    : "";
            answer.AppendLine(
                $"- {day.Date:yyyy-MM-dd}, {MarkdownTable.EscapeCell(day.Insider)}, {day.Side}, {security}: {Prints(day.Prints)}, {McpFormat.WholeNumber(day.Shares)} shares, {Value(day.Value, day.Prints, day.PricedPrints)}{average}; 10b5-1 checked {day.PlanChecked}, not checked {day.PlanNotChecked}, not recorded {day.PlanNotRecorded}"
            );
        }
        if (days.Count > DayLines)
            answer.AppendLine(
                $"- {McpFormat.WholeNumber(days.Count - DayLines)} more, older or smaller; {Narrow}"
            );
    }

    private void AppendInsiders(StringBuilder answer)
    {
        var insiders = Days.GroupBy(d => (d.InsiderOwnerId, d.Code))
            .Select(g => new
            {
                g.Key,
                g.First().Insider,
                g.First().Side,
                Prints = g.Sum(d => d.Prints),
                PricedPrints = g.Sum(d => d.PricedPrints),
                Value = ExactDollars.Sum(g.Select(d => d.Value)),
            })
            .OrderByDescending(i => i.Value.Units)
            .ThenBy(i => i.Insider, StringComparer.Ordinal)
            .ThenBy(i => i.Key.InsiderOwnerId)
            .ThenBy(i => i.Key.Code)
            .ToList();

        answer.AppendLine();
        answer.AppendLine(
            "Each insider over all matching dates (no share total: shares are as filed, before any later split):"
        );
        foreach (var insider in insiders.Take(InsiderLines))
            answer.AppendLine(
                $"- {MarkdownTable.EscapeCell(insider.Insider)}, {insider.Side}: {Prints(insider.Prints)}, {Value(insider.Value, insider.Prints, insider.PricedPrints)}"
            );
        if (insiders.Count > InsiderLines)
            answer.AppendLine(
                $"- {McpFormat.WholeNumber(insiders.Count - InsiderLines)} more, smaller by value; {Narrow}"
            );
    }

    private static string Prints(int count) => Count(count, "print");

    private static string Count(int count, string noun) =>
        $"{McpFormat.WholeNumber(count)} {noun}{(count == 1 ? "" : "s")}";

    private static string Dollars(ExactDollars value) =>
        $"${McpFormat.WholeNumber(value.ToWholeDollars())}";

    private static string Value(ExactDollars value, int prints, int priced)
    {
        if (priced == 0)
            return "no valid price";
        var amount = Dollars(value);
        return priced == prints
            ? amount
            : $"{amount} ({Prints(prints - priced)} without a valid price left out)";
    }
}
