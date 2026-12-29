using System.ComponentModel;
using System.Globalization;
using System.Text;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Contracts;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Holdings.Mcp.Tools;

[McpServerToolType]
public class CloneBacktestTools
{
    private const int DefaultWindowYears = 3;
    private const int MinWindowYears = 1;
    private const int MaxWindowYears = 20;
    private const int MaxListedExits = 10;

    private readonly HoldingsCloneBacktestProvider _backtestProvider;
    private readonly FundScoringManager _scoring;
    private readonly InstitutionalHolderRepository _holderRepository;
    private readonly IInstitutionLinkBuilder _institutionLinkBuilder;
    private readonly McpToolRunner _runner;

    public CloneBacktestTools(
        HoldingsCloneBacktestProvider backtestProvider,
        FundScoringManager scoring,
        InstitutionalHolderRepository holderRepository,
        ErrorManager errorManager,
        ILogger<CloneBacktestTools> logger,
        IInstitutionLinkBuilder institutionLinkBuilder = null
    )
    {
        _backtestProvider = backtestProvider;
        _scoring = scoring;
        _holderRepository = holderRepository;
        _institutionLinkBuilder = institutionLinkBuilder;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(
        Name = "GetInstitutionCloneBacktest",
        Title = "13F Portfolio Clone Backtest",
        ReadOnly = true
    )]
    [Description(
        "Backtest how cloning an institution's reported 13F portfolio would have performed against a market benchmark, over a trailing window (windowYears) or a fromDate/toDate range. Rebalances into each quarterly 13F snapshot on the SEC filing lag, at raw closing prices. Returns price return (dividends excluded), CAGR and max drawdown for the clone and benchmark, plus price-return alpha. Returns are unavailable when the benchmark, or holdings that together exceed 0.05% of a portfolio, cross a split without a certified price basis; below that they are left out and named. The window is never shortened to hide a split. A listing that ended before a rebalance is not bought; one that ends while held stays at its last traded close until the next rebalance, reported as an unresolved exit with its weight."
    )]
    public Task<string> GetInstitutionCloneBacktest(
        [Description(
            "Institution name or SEC CIK ('Berkshire Hathaway', '1067983'). A unique partial name or verified alias resolves; an ambiguous one returns candidate CIKs"
        )]
            string institution,
        [Description("Benchmark ticker (default SPY)")] string benchmark = "SPY",
        [Description(
            "Years back from today (default 3; clamped to 1-20; ignored when fromDate or toDate is set)"
        )]
            int windowYears = DefaultWindowYears,
        [Description("First day, YYYY-MM-DD, for a fixed historical window; overrides windowYears")]
            string fromDate = null,
        [Description("Last day, YYYY-MM-DD (default today when only fromDate is given)")]
            string toDate = null
    )
    {
        return _runner.Execute(
            async () =>
            {
                var requestedYears = windowYears;
                windowYears = Math.Clamp(windowYears, MinWindowYears, MaxWindowYears);

                DateOnly? explicitFrom = null;
                DateOnly? explicitTo = null;
                if (!string.IsNullOrWhiteSpace(fromDate))
                {
                    if (!McpOutput.TryParseDate(fromDate, out var parsedFrom))
                        return McpOutput.InvalidArgument("fromDate", fromDate, "YYYY-MM-DD");
                    explicitFrom = DateOnly.FromDateTime(parsedFrom);
                }
                if (!string.IsNullOrWhiteSpace(toDate))
                {
                    if (!McpOutput.TryParseDate(toDate, out var parsedTo))
                        return McpOutput.InvalidArgument("toDate", toDate, "YYYY-MM-DD");
                    explicitTo = DateOnly.FromDateTime(parsedTo);
                }
                if (explicitTo.HasValue && !explicitFrom.HasValue)
                    return "toDate requires fromDate — pass both to anchor the window.";

                var resolution = await _holderRepository.ResolveNameOrCik(institution);
                if (resolution.Selected == null)
                {
                    if (resolution.Candidates.Count == 0)
                        return $"No match for '{institution}' in the tracked 13F filer set.";
                    return $"'{institution}' is ambiguous in the tracked 13F filer set: "
                        + FormatCandidatesWithLinks(resolution.Candidates, _institutionLinkBuilder)
                        + ". Pass the intended SEC CIK or an exact filed name.";
                }
                var holder = resolution.Selected.Holder;

                var to = explicitTo ?? DateOnly.FromDateTime(DateTime.UtcNow);
                var from = explicitFrom ?? to.AddYears(-windowYears);
                if (from >= to)
                    return $"fromDate {FormatDate(from)} must be before toDate {FormatDate(to)}.";

                var outcome = await _backtestProvider.Run(
                    holder.Cik,
                    from,
                    to,
                    benchmark,
                    allowPartial: true
                );

                if (outcome.BenchmarkNotFound)
                    return $"Benchmark ticker '{outcome.Benchmark}' is not known.";

                if (outcome.Result.Points.Count == 0)
                {
                    var missingPage = _institutionLinkBuilder?.BuildInstitutionUrl(
                        holder.Cik,
                        holder.Name
                    );
                    var reason =
                        $"Could not backtest {holder.Name} (CIK {holder.Cik}): "
                        + (outcome.Result.Reason ?? "no data available for the requested window.");
                    // Scores exist for trailing windows only.
                    var lastConfirmed = explicitFrom.HasValue
                        ? null
                        : await _scoring.GetLastConfirmed(
                            holder,
                            outcome.Result,
                            windowYears,
                            outcome.Benchmark
                        );
                    if (lastConfirmed != null)
                        reason += $"\n{FormatLastConfirmed(lastConfirmed)}";
                    return string.IsNullOrEmpty(missingPage)
                        ? reason
                        : $"{reason}\nPage: {missingPage}";
                }

                var notes = BuildNotes(
                    outcome,
                    from,
                    explicitFrom.HasValue,
                    requestedYears,
                    windowYears
                );
                return Render(holder, outcome, notes, _institutionLinkBuilder);
            },
            "GetInstitutionCloneBacktest",
            $"institution: {institution}"
        );
    }

    // The annotation lines that keep the numbers honest: a clamped windowYears, a window shortened
    // by the available 13F history, the holdings a partial result leaves out, and those whose
    // listing ended while they were held. Ambiguous filer
    // names now fail before simulation.
    private static List<string> BuildNotes(
        CloneBacktestOutcome outcome,
        DateOnly requestedFrom,
        bool explicitWindow,
        int requestedYears,
        int clampedYears
    )
    {
        var notes = new List<string>();
        if (!explicitWindow && requestedYears != clampedYears)
            notes.Add(
                $"Note: windowYears {requestedYears} is outside 1-20 and was clamped to {clampedYears}."
            );
        var result = outcome.Result;
        if (result.StartDate > requestedFrom)
        {
            var coveredYears = (result.EndDate.DayNumber - result.StartDate.DayNumber) / 365.25;
            notes.Add(
                $"Note: requested window starts {FormatDate(requestedFrom)}, but the filer's usable 13F/price history begins "
                    + $"{FormatDate(result.StartDate)} — the simulation covers ~{McpFormat.Invariant(coveredYears, "0.0")} years."
            );
        }
        if (result.LeftOut != null)
            notes.Add(result.LeftOut.Note);
        if (result.UnresolvedExits != null)
            notes.Add(result.UnresolvedExits.Note);
        return notes;
    }

    private static string FormatLastConfirmed(FundScore score) =>
        $"Last confirmed: price return {FormatPercent(score.PortfolioTotalReturnPercent)} from "
        + $"{FormatDate(score.WindowStart)} to {FormatDate(score.WindowEnd)} "
        + $"({score.BenchmarkTicker} {FormatPercent(score.BenchmarkTotalReturnPercent)}).";

    private static string FormatCandidates(
        IReadOnlyList<InstitutionalHolderSearchMatch> candidates
    ) => FormatCandidatesWithLinks(candidates, null);

    internal static string FormatCandidatesWithLinks(
        IReadOnlyList<InstitutionalHolderSearchMatch> candidates,
        IInstitutionLinkBuilder institutionLinkBuilder
    ) =>
        string.Join(
            "; ",
            candidates.Select(c =>
            {
                var page = institutionLinkBuilder?.BuildInstitutionUrl(c.Holder.Cik, c.Holder.Name);
                var pageSuffix = string.IsNullOrEmpty(page) ? "" : $", page {page}";
                return $"{MarkdownTable.EscapeCell(c.Holder.Name, "—")} (CIK {c.Holder.Cik}, latest {FormatOptionalDate(c.LatestReportDate)}, tracked 13F value {FormatOptionalDollars(c.ReportedAum)}, positions {FormatOptionalCount(c.PositionCount)}{pageSuffix})";
            })
        );

    private static string FormatOptionalDate(DateOnly? value) =>
        value == null ? "—" : McpFormat.Invariant(value.Value, "yyyy-MM-dd");

    private static string FormatOptionalDollars(long? value) =>
        value == null ? "—" : $"${McpFormat.WholeNumber(value.Value)}";

    private static string FormatOptionalCount(int? value) =>
        value == null ? "—" : McpFormat.WholeNumber(value.Value);

    private static string Render(
        InstitutionalHolder holder,
        CloneBacktestOutcome outcome,
        List<string> notes,
        IInstitutionLinkBuilder institutionLinkBuilder = null
    )
    {
        var result = outcome.Result;
        var portfolio = result.PortfolioSummary;
        var benchmark = result.BenchmarkSummary;
        var alpha = portfolio.TotalReturnPercent - benchmark.TotalReturnPercent;
        // On every figure of the clone: an answer that quotes only the numbers drops the note above them.
        var partial = result.LeftOut == null ? "" : " (partial)";

        var output = new StringBuilder();
        output.AppendLine(
            $"Clone backtest of {holder.Name} (CIK {holder.Cik}) vs {outcome.BenchmarkName} "
                + $"({outcome.Benchmark}), {FormatDate(result.StartDate)} to {FormatDate(result.EndDate)}:"
        );
        var page = institutionLinkBuilder?.BuildInstitutionUrl(holder.Cik, holder.Name);
        if (!string.IsNullOrEmpty(page))
            output.AppendLine($"Page: {page}");
        foreach (var note in notes)
            output.AppendLine(note);
        output.AppendLine();
        output.AppendLine("| Strategy | Price return | Price CAGR | Max drawdown |");
        output.AppendLine("|---|---|---|---|");
        output.AppendLine(
            $"| Cloned portfolio{partial} | {FormatPercent(portfolio.TotalReturnPercent)}{partial} | "
                + $"{FormatCagr(portfolio.CagrPercent)}{(portfolio.CagrPercent.HasValue ? partial : "")} | "
                + $"{FormatDrawdown(portfolio.MaxDrawdownPercent)}{partial} |"
        );
        output.AppendLine(
            $"| {outcome.Benchmark} | {FormatPercent(benchmark.TotalReturnPercent)} | "
                + $"{FormatCagr(benchmark.CagrPercent)} | {FormatDrawdown(benchmark.MaxDrawdownPercent)} |"
        );
        output.AppendLine();
        output.AppendLine(
            $"Alpha vs benchmark (price return): {FormatPercent(alpha)}{partial}. "
                + $"{result.Points.Count} calendar days simulated."
        );
        output.AppendLine(
            "Raw closing prices are used, so dividends are excluded. Returns are unavailable when the benchmark, or "
                + $"holdings that together exceed {McpFormat.Invariant(HoldingsBacktestCalculator.MaxLeftOutPercent, "0.00")}% of a "
                + "portfolio, cross a captured split without a certified price basis; below that they are left out and named."
        );

        // A clone is long-only, so a filer who expresses its thesis in options is only partly
        // tracked — and the answer above then describes the leftovers rather than the manager.
        // Stating that is not optional garnish: a model reading this tool has no other way to know,
        // and will otherwise report the number as the manager's performance.
        var coverage = result.Coverage;
        if (coverage is { QuartersMeasured: > 0 })
        {
            output.AppendLine();
            output.AppendLine(
                $"Coverage: the clone tracks {FormatShare(coverage.AverageLongPercent)} of "
                    + $"{holder.Name}'s published tracked 13F value on average across {coverage.QuartersMeasured} "
                    + $"quarter(s), and as little as {FormatShare(coverage.MinimumLongPercent)} in its "
                    + "thinnest quarter. "
                    + (
                        coverage.AverageUnpricedPercent > 0
                            ? "The remainder is option positions, which a long-only clone cannot replicate, and "
                                + $"holdings with no stored price on the rebalance date, such as delisted companies or former tickers ({FormatShare(coverage.AverageUnpricedPercent)} "
                                + "of value on average); both are excluded."
                                + (
                                    coverage.EndedHoldings > 0
                                        ? $" Of these, {coverage.EndedHoldings} holding(s) ({FormatShare(coverage.AverageEndedPercent)} of value on average) "
                                            + "were not bought because their listing had ended before the rebalance."
                                        : ""
                                )
                            : "The remainder is option positions, which a long-only clone "
                                + "cannot replicate and excludes."
                    )
                    + (
                        result.LeftOut == null
                            ? ""
                            : " The holdings named above as left out are not tracked either."
                    )
            );
            if (!coverage.IsRepresentative)
            {
                output.AppendLine(
                    "WARNING: most of this filer's reported book is options"
                        + (
                            coverage.AverageUnpricedPercent > 0
                                ? " or holdings with no stored price on the rebalance date"
                                : ""
                        )
                        + ", so the return above is "
                        + "the performance of the residual equity positions, NOT of this manager. Do "
                        + "not present it as their track record; a manager whose options thesis lost "
                        + "money can still show a large positive clone return."
                );
            }
        }

        if (result.UnresolvedExits != null)
        {
            output.AppendLine();
            AppendUnresolvedExits(output, result.UnresolvedExits);
        }

        if (result.TruncatedAt.HasValue)
        {
            output.AppendLine(
                $"Note: {holder.Name} has stopped filing, so the simulation ends on "
                    + $"{FormatDate(result.TruncatedAt.Value)} — the point its last reported "
                    + "portfolio went stale — rather than marking that portfolio forward to today."
            );
        }

        return output.ToString();
    }

    // Largest first, because the list is cut and the total weight is stated above the figures.
    private static void AppendUnresolvedExits(StringBuilder output, BacktestUnresolvedExits exits)
    {
        output.AppendLine("| Unresolved exit | Last listed | Last close | Held until | Weight |");
        output.AppendLine("|---|---|---|---|---|");
        foreach (var exit in exits.Holdings.OrderByDescending(e => e.Percent).Take(MaxListedExits))
            output.AppendLine(
                $"| {MarkdownTable.EscapeCell(exit.ListedTicker, "—")}{(exit.RenamedTo == null ? "" : $" (ticker changed, now {MarkdownTable.EscapeCell(exit.RenamedTo, "—")})")} | {FormatDate(exit.EndedOn)} | {FormatDate(exit.LastCloseOn)} | "
                    + $"{FormatDate(exit.HeldUntil)} | {McpFormat.Invariant(exit.Percent, "0.00")}% |"
            );
        if (exits.Count > MaxListedExits)
            output.AppendLine($"The {MaxListedExits} largest of {exits.Count} are listed.");
    }

    // Unsigned share of a whole, one decimal — coverage is never negative, so the signed format
    // used for returns would render a misleading leading "+".
    private static string FormatShare(decimal value) => McpFormat.Invariant(value, "0.0") + "%";

    // Signed percentage with one decimal, invariant culture so MCP markdown stays locale-stable.
    private static string FormatPercent(decimal value) =>
        McpFormat.Invariant(value, "+0.0;-0.0;0.0") + "%";

    // Max drawdown is a positive loss magnitude; rendering it through the signed formatter
    // produced "+20.2%", which reads as a gain. Unsigned under the "Max drawdown" header.
    private static string FormatDrawdown(decimal value) => McpFormat.Invariant(value, "0.0") + "%";

    // CagrPercent is null when the window is too short to annualize meaningfully.
    private static string FormatCagr(decimal? value) =>
        value.HasValue ? FormatPercent(value.Value) : "—";

    private static string FormatDate(DateOnly date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
