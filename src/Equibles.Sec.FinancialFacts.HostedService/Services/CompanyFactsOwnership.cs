using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// The stored side of <see cref="RegistrantOwnership"/> for the Company Facts import. SEC lists a filing's untagged
/// facts under one of its registrants' CIKs, sometimes a co-registrant's, though they are the filer's.
/// </summary>
internal sealed class CompanyFactsOwnership(IServiceScopeFactory scopeFactory)
{
    private static readonly string[] PeriodicForms =
    [
        .. XbrlFactExtractionService.DomesticPeriodicForms.Select(form => form.DisplayName),
    ];

    /// <summary>
    /// The accessions whose Company Facts rows this import may not store: <paramref name="Refused"/> ones are another
    /// company's figures, <paramref name="Waiting"/> ones are shared filings whose cover does not settle it yet.
    /// </summary>
    internal sealed record Verdict(HashSet<string> Refused, HashSet<string> Waiting)
    {
        internal bool Withholds(string accession) =>
            accession != null && (Refused.Contains(accession) || Waiting.Contains(accession));
    }

    /// <summary>Takes the withheld rows out of the responses, before anything reads them.</summary>
    internal async Task<Verdict> Withhold(
        EquityIssuer stock,
        IReadOnlyCollection<CompanyFactsResponse> responses,
        CancellationToken cancellationToken
    )
    {
        var units = responses
            .SelectMany(response => response.Facts.Values)
            .SelectMany(concepts => concepts.Values)
            .SelectMany(concept => concept.Units.Values)
            .ToList();
        var accessions = units
            .SelectMany(values => values)
            .Where(value => value.Accn != null && PeriodicForms.Contains(value.Form))
            .Select(value => value.Accn)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var verdict = await Read(stock, accessions, cancellationToken);
        if (verdict.Refused.Count > 0 || verdict.Waiting.Count > 0)
            foreach (var values in units)
                values.RemoveAll(value => verdict.Withholds(value.Accn));
        return verdict;
    }

    private async Task<Verdict> Read(
        EquityIssuer stock,
        List<string> accessions,
        CancellationToken cancellationToken
    )
    {
        var refused = new HashSet<string>(StringComparer.Ordinal);
        var waiting = new HashSet<string>(StringComparer.Ordinal);
        if (accessions.Count == 0)
            return new Verdict(refused, waiting);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var statements = db.Set<IssuerCoverStatement>();
        var own = (
            await statements
                .Where(row =>
                    row.EquityIssuerId == stock.Id
                    && row.RegistrantRole != FilingRegistrantRole.NotEvaluated
                )
                .Select(row => new { row.AccessionNumber, row.RegistrantRole })
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.AccessionNumber, row => row.RegistrantRole);
        var others = (
            await new DocumentRepository(db)
                .GetLiveDocuments()
                .Where(copy =>
                    copy.EquityIssuerId != stock.Id && accessions.Contains(copy.AccessionNumber)
                )
                .Select(copy => new
                {
                    copy.AccessionNumber,
                    copy.Issuer.Cik,
                    copy.Issuer.SecondaryCiks,
                    IsFiler = statements.Any(row =>
                        row.DocumentId == copy.Id
                        && row.RegistrantRole == FilingRegistrantRole.Filer
                    ),
                })
                .ToListAsync(cancellationToken)
        ).ToLookup(copy => copy.AccessionNumber);
        var ciks = Canonical(stock.Cik, stock.SecondaryCiks);

        foreach (var accession in accessions)
        {
            var role = own[accession].FirstOrDefault();
            if (role == FilingRegistrantRole.CoRegistrant)
                refused.Add(accession);
            else if (role == FilingRegistrantRole.Filer || !others.Contains(accession))
                continue;
            // Its own copy may never be stored; another company's cover naming that company the filer settles it.
            else if (
                others[accession]
                    .Any(copy =>
                        copy.IsFiler && !Canonical(copy.Cik, copy.SecondaryCiks).Overlaps(ciks)
                    )
            )
                refused.Add(accession);
            else
                waiting.Add(accession);
        }
        return new Verdict(refused, waiting);
    }

    /// <summary>
    /// Deletes the Company Facts rows an earlier import stored under refused accessions. The filing reader has already
    /// done so wherever it read the issuer's own copy; one it finds there again was written since, possibly over a
    /// figure of the company's own, so that copy is read again.
    /// </summary>
    internal async Task<int> RemoveRefused(
        EquityIssuer stock,
        IReadOnlyCollection<string> refused,
        CancellationToken cancellationToken
    )
    {
        if (refused.Count == 0)
            return 0;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var rows = db.Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == stock.Id
                && fact.DimensionsKey == ""
                && fact.Source == FinancialFactSource.CompanyFacts
                && refused.Contains(fact.AccessionNumber)
            );
        var stale = await rows.Select(fact => fact.AccessionNumber)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (stale.Count == 0)
            return 0;
        await db.Set<Document>()
            .Where(copy =>
                copy.EquityIssuerId == stock.Id
                && stale.Contains(copy.AccessionNumber)
                && copy.XbrlFactsVersion >= XbrlFactExtractionService.RegistrantReplayVersion
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(
                            copy => copy.XbrlFactsVersion,
                            XbrlFactExtractionService.CoverRestatementVersion
                        )
                        .SetProperty(copy => copy.XbrlFactsAttempts, 0),
                cancellationToken
            );
        return await rows.ExecuteDeleteAsync(cancellationToken);
    }

    private static HashSet<string> Canonical(string cik, IEnumerable<string> secondary) =>
        new[] { cik }
            .Concat(secondary ?? [])
            .Select(CikNormalizer.Canonicalize)
            .Where(value => value != null)
            .ToHashSet(StringComparer.Ordinal);
}
