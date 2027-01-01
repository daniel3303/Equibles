using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.Repositories;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>Reads what finding the unrecorded numbers and judging them both need.</summary>
[Service]
public class CusipCandidateReader(
    EquityIssuerTickerEvidenceRepository statements,
    BeneficialOwnershipFilingDetailRepository ownershipFilings,
    InstitutionalHoldingRepository holdings
)
{
    private const int SymbolsPerQuery = 900;
    private const int NumbersPerTitleQuery = 20;
    private const int TitlePositionsPerNumber = 2000;

    /// <summary>Who stated the given archive symbols on a cover page, and when.</summary>
    // The archive spells every symbol without separators, so a statement that has one ("BRK-B")
    // cannot be asked for by the archive's spelling and is matched here.
    public async Task<ILookup<string, (Guid IssuerId, DateOnly FiledOn)>> LoadStatements(
        IReadOnlySet<string> symbols,
        CancellationToken cancellationToken
    )
    {
        var rows = new List<(string Symbol, (Guid, DateOnly) Statement)>();
        async Task Read(IQueryable<EquityIssuerTickerEvidence> query)
        {
            var read = await query
                .Select(row => new
                {
                    row.EquityIssuerId,
                    row.Ticker,
                    row.FiledDate,
                })
                .Distinct()
                .ToListAsync(cancellationToken);
            rows.AddRange(
                read.Select(row =>
                    (
                        TickerNormalizer.ArchiveSymbol(row.Ticker),
                        (row.EquityIssuerId, row.FiledDate)
                    )
                )
            );
        }
        foreach (var chunk in symbols.Chunk(SymbolsPerQuery))
            await Read(statements.GetByTickers(chunk));
        await Read(
            statements
                .GetAll()
                .Where(row =>
                    row.Ticker.Contains("-")
                    || row.Ticker.Contains(".")
                    || row.Ticker.Contains("/")
                    || row.Ticker.Contains(" ")
                )
        );
        return rows.Where(row => symbols.Contains(row.Symbol))
            .ToLookup(row => row.Symbol, row => row.Statement, StringComparer.Ordinal);
    }

    /// <summary>The class each unrecorded number reads as.</summary>
    public async Task<Dictionary<(Guid IssuerId, string Cusip), CusipClassReading>> ReadClasses(
        CusipHandoverDirectory directory,
        IReadOnlyCollection<(Guid IssuerId, string Cusip, string Symbol)> found,
        CancellationToken cancellationToken
    )
    {
        var numbers = found.Select(number => number.Cusip).Distinct().ToList();
        var titles = (
            await ownershipFilings
                .GetAll()
                .Where(filing =>
                    numbers.Contains(filing.IssuerCusip.ToUpper())
                    && filing.SecuritiesClassTitle != null
                )
                .Select(filing => new
                {
                    Cusip = filing.IssuerCusip.ToUpper(),
                    filing.FilerCik,
                    filing.SecuritiesClassTitle,
                })
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToLookup(
            row => row.Cusip,
            row => new OwnershipClassTitle(
                row.FilerCik,
                row.SecuritiesClassTitle,
                ListedSecurityClassifier.Classify(row.SecuritiesClassTitle)
            ),
            StringComparer.Ordinal
        );

        var evidence = found
            .Select(number => number.IssuerId)
            .Distinct()
            .ToDictionary(id => id, directory.Evidence);
        CusipClassReading Read((Guid IssuerId, string Cusip, string Symbol) number) =>
            CusipClassReading.ReadUnrecorded(
                evidence[number.IssuerId],
                number.Cusip,
                number.Symbol,
                titles[number.Cusip]
            );

        // Only a number nothing else reads takes the main share's reading, which can rest on what
        // 13F filers call it; those titles are read for no other issuer.
        var leaning = found
            .Where(number =>
                evidence[number.IssuerId].MainCusip != null
                && number.Symbol
                    == TickerNormalizer.ArchiveSymbol(evidence[number.IssuerId].MainTicker)
                && CusipClassReading.ReadUnrecorded(
                    evidence[number.IssuerId] with
                    {
                        MainTicker = string.Empty,
                    },
                    number.Cusip,
                    number.Symbol,
                    titles[number.Cusip]
                )
                    is { IsRead: false, Disputed: false }
            )
            .Select(number => number.IssuerId)
            .Distinct();
        foreach (var issuers in leaning.Chunk(NumbersPerTitleQuery))
        {
            var filed = (
                await holdings.Get13FClassTitles(
                    issuers,
                    issuers.Select(id => evidence[id].MainCusip).ToList(),
                    TitlePositionsPerNumber,
                    cancellationToken
                )
            ).ToLookup(row => row.EquityIssuerId);
            foreach (var issuerId in issuers)
                evidence[issuerId] = evidence[issuerId] with
                {
                    FiledTitles = filed[issuerId]
                        .Select(row => new FiledTitleCount(row.Cusip, row.Title, row.Filers))
                        .ToLookup(title => title.Cusip, StringComparer.Ordinal),
                };
        }
        return found.ToDictionary(number => (number.IssuerId, number.Cusip), Read);
    }
}
