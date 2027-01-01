using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>Reads cover-page statements by the symbol as the fails archive spells it.</summary>
public static class ArchiveSymbolStatements
{
    private const int SymbolsPerQuery = 900;

    /// <summary>Who stated the given archive symbols on a cover page, and when.</summary>
    // The archive spells every symbol without separators, so a statement that has one ("BRK-B")
    // cannot be asked for by the archive's spelling and is matched here.
    public static async Task<ILookup<string, (Guid IssuerId, DateOnly FiledOn)>> Load(
        EquityIssuerTickerEvidenceRepository statements,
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
}
