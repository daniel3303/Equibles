using System.Text;
using Equibles.Core.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.Mcp.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.InsiderTrading.Mcp.Totals;

// What a GetInsiderTransactions answer states above its rows: how many transactions match, and what the open-market
// purchases and sales among them add up to. Shares are as filed, so they are only added within one day, which no split
// divides; a window states value alone. Nothing is added across insiders.
internal sealed record InsiderTransactionTotals(int Matching, IReadOnlyList<InsiderDayTotal> Days)
{
    private const int DayLines = 10;
    private const int InsiderLines = 10;

    private const string Narrow =
        "narrow with fromDate/toDate, insiderName or transactionType to see them.";

    // One statement counts every match and sums the trades: finding related owners' copies costs far more than the
    // grouping, so a count of its own would nearly double the work. Every other row falls into the group without an owner.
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
                InsiderOwnerId = r.IsTrade ? (Guid?)r.Transaction.InsiderOwnerId : null,
                // In the key because an aggregate over a joined name reruns per group.
                Insider = r.IsTrade ? r.Insider : null,
                Date = r.IsTrade ? (DateOnly?)r.Transaction.TransactionDate : null,
                Code = r.IsTrade ? (TransactionCode?)r.Transaction.TransactionCode : null,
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

        var days = groups
            .Where(g => g.Key.InsiderOwnerId != null)
            .Select(g => new InsiderDayTotal(
                g.Key.InsiderOwnerId.Value,
                g.Key.Insider,
                g.Key.Date.Value,
                g.Key.Code.Value,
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
        return new InsiderTransactionTotals(groups.Sum(g => g.Prints), days);
    }

    // Lines rather than tables: the answer's one table stays its rows.
    public void AppendTo(StringBuilder answer)
    {
        if (Days.Count == 0)
            return;

        answer.AppendLine();
        answer.AppendLine(
            "Buy and Sell totals over every matching transaction, not only this page (non-derivative securities; a print without a valid price counts as a print but not in value or average):"
        );
        AppendDays(answer);
        AppendInsiders(answer);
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

    private static string Prints(int count) =>
        $"{McpFormat.WholeNumber(count)} print{(count == 1 ? "" : "s")}";

    private static string Value(ExactDollars value, int prints, int priced)
    {
        if (priced == 0)
            return "no valid price";
        var amount = $"${McpFormat.WholeNumber(value.ToWholeDollars())}";
        return priced == prints
            ? amount
            : $"{amount} ({Prints(prints - priced)} without a valid price left out)";
    }
}
