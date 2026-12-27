using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>What the store knows about the currency of a European report's per-share figures.</summary>
internal static class PerShareCurrencyEvidence
{
    /// <summary>
    /// The currencies the issuer's European reports for other periods state all their money in. A copy of the same
    /// report repeats its tagging and is no second opinion.
    /// </summary>
    public static async Task<IReadOnlySet<string>> OtherReportCurrencies(
        EquiblesFinancialDbContext dbContext,
        Document document,
        CancellationToken cancellationToken
    )
    {
        var units = await dbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == document.EquityIssuerId
                && fact.DimensionsKey == ""
                && fact.Unit.Length == 3
                && fact.DocumentId != document.Id
                && fact.Document.ReportingForDate != document.ReportingForDate
                && (
                    fact.Form == DocumentType.EsefAnnualReport
                    || fact.Form == DocumentType.EsefReport
                )
            )
            .Select(fact => new { fact.DocumentId, fact.Unit })
            .Distinct()
            .ToListAsync(cancellationToken);
        return units
            .Where(row => row.Unit.All(char.IsAsciiLetterUpper))
            .GroupBy(row => row.DocumentId, row => row.Unit)
            .Where(report => report.Count() == 1)
            .Select(report => report.Single())
            .ToHashSet(StringComparer.Ordinal);
    }
}
