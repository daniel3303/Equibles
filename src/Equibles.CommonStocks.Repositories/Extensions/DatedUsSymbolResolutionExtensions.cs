using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories.Extensions;

/// <summary>
/// Reads the retired US line a <see cref="DatedUsSymbol"/> names. It reaches a company its bare ticker cannot: one whose
/// ticker trades for somebody else now, or one of several companies that left the same ticker.
/// </summary>
public static class DatedUsSymbolResolutionExtensions
{
    /// <summary>
    /// The one retired US line a dated symbol names, with its company. A date or a year that fits no line, or more than
    /// one, reads nothing, and the error names the dated symbols the ticker does have.
    /// </summary>
    public static async Task<(
        EquityIssuer Stock,
        EquityListing Line,
        string Error
    )> ResolveDatedUsLine(this EquityIssuerRepository repository, string symbol)
    {
        if (!DatedUsSymbol.TryParse(symbol, out var asked))
            return (null, null, CommonStockRepositoryExtensions.NotFound(symbol));

        var (named, candidates) = await repository.FindDatedUsLines(asked);
        if (named.Count == 1)
        {
            var (stock, line) = await repository.Load(named[0]);
            return (stock, line, null);
        }

        return named.Count > 1
            ? (
                null,
                null,
                NameDatedSymbols(CommonStockRepositoryExtensions.Ambiguous(symbol), named)
            )
            : (
                null,
                null,
                NameDatedSymbols(CommonStockRepositoryExtensions.NotFound(symbol), candidates)
            );
    }

    /// <summary>
    /// The retired line a dated symbol names, when <paramref name="read"/>, the line a host answers it from, still
    /// trades: a ticker change keeps one price series on the line the company trades today. The answer then ends with the
    /// retired line and prints its dated symbol. Null for any other symbol, and when the read line is the retired one.
    /// </summary>
    public static async Task<EquityListing> EndedLineBehind(
        this EquityIssuerRepository repository,
        string symbol,
        EquityListing read
    ) =>
        read is { Active: true } && DatedUsSymbol.TryParse(symbol, out _)
            ? (await repository.ResolveDatedUsLine(symbol)).Line
            : null;

    /// <summary>
    /// The symbol an answer about a line prints, one that always reads that line back:
    /// <see cref="EquityListingSymbol.Display(EquityListing)"/>, or the dated symbol of a retired US line whose bare
    /// ticker reads something else. A retired line with no delisting date has no other symbol than its ticker.
    /// </summary>
    public static async Task<string> DisplaySymbol(
        this EquityIssuerRepository repository,
        EquityListing line
    )
    {
        var dated = DatedUsSymbol.Of(line);
        if (dated == null)
            return EquityListingSymbol.Display(line);

        var (reader, _) = await repository.ResolveByTickerIncludingDelisted(line.Ticker);
        var read = reader
            ?.Securities.SelectMany(security => security.Listings)
            .Where(listing => listing.MarketCountryCode == "US" && listing.Ticker == line.Ticker)
            .Take(2)
            .ToList();
        return read is [{ } only] && only.Id == line.Id ? line.Ticker : dated;
    }

    /// <summary>
    /// <paramref name="reply"/> followed by the dated symbols of the retired US lines that carried a ticker under any of
    /// these spellings; unchanged when none has one.
    /// </summary>
    internal static async Task<string> NameDatedSymbols(
        this EquityIssuerRepository repository,
        string reply,
        IReadOnlyCollection<string> spellings
    ) => NameDatedSymbols(reply, await repository.ReadDatedUsLines(spellings));

    /// <summary>The one line a dated symbol names, with its company, or the note that lists the ones there are.</summary>
    internal static async Task<(
        EquityIssuer Stock,
        EquityListing Line,
        string Note
    )> DescribeDatedUsLine(this EquityIssuerRepository repository, DatedUsSymbol asked)
    {
        var (named, candidates) = await repository.FindDatedUsLines(asked);
        if (named.Count != 1)
            return (null, null, NameDatedSymbols("", named.Count > 1 ? named : candidates).Trim());
        var (stock, line) = await repository.Load(named[0]);
        return (stock, line, null);
    }

    private static async Task<(EquityIssuer Stock, EquityListing Line)> Load(
        this EquityIssuerRepository repository,
        DatedUsLine named
    )
    {
        var stock = await repository
            .GetAll()
            .FirstAsync(candidate => candidate.Id == named.IssuerId);
        var line = stock
            .Securities.SelectMany(security => security.Listings)
            .First(listing => listing.Id == named.LineId);
        return (stock, line);
    }

    // The literal spelling answers before its dash form, as on a bare ticker.
    private static async Task<(
        IReadOnlyList<DatedUsLine> Named,
        IReadOnlyList<DatedUsLine> Candidates
    )> FindDatedUsLines(this EquityIssuerRepository repository, DatedUsSymbol asked)
    {
        string[] spellings = [asked.Ticker, asked.Ticker.Replace('.', '-')];
        var candidates = await repository.ReadDatedUsLines(spellings);
        foreach (var spelling in spellings)
        {
            var named = candidates
                .Where(line => line.Ticker == spelling && asked.Fits(line.DelistedOn))
                .ToList();
            if (named.Count > 0)
                return (named, candidates);
        }
        return ([], candidates);
    }

    private static async Task<IReadOnlyList<DatedUsLine>> ReadDatedUsLines(
        this EquityIssuerRepository repository,
        IReadOnlyCollection<string> spellings
    ) =>
        await repository
            .GetListings()
            .Where(DatedUsSymbol.HasOne)
            .Where(line => spellings.Contains(line.Ticker))
            .OrderBy(line => line.DelistedOn)
            .ThenBy(line => line.Id)
            .Select(line => new DatedUsLine(
                line.Id,
                line.Security.EquityIssuerId,
                line.Security.Issuer.Name,
                line.Ticker,
                line.DelistedOn.Value
            ))
            .ToListAsync();

    // Two lines of one ticker delisted on one day share a symbol that reads neither, so it is never offered.
    private static string NameDatedSymbols(string reply, IReadOnlyList<DatedUsLine> lines)
    {
        var symbols = lines
            .GroupBy(line => line.Symbol, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .Select(group => $"{group.Key} ({group.Single().CompanyName})")
            .ToList();
        return symbols.Count == 0
            ? reply
            : $"{reply} Retired US listings are read by ticker and delisting date: {string.Join(", ", symbols)}.";
    }

    internal sealed record DatedUsLine(
        Guid LineId,
        Guid IssuerId,
        string CompanyName,
        string Ticker,
        DateOnly DelistedOn
    )
    {
        public string Symbol => DatedUsSymbol.Of(Ticker, DelistedOn);
    }
}
