using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// The shares outstanding an issuer reports. A company that counts its shares on its cover page or its balance sheet
/// uses <c>ifrs-full:NumberOfSharesOutstanding</c> in its notes, as often for its options, its treasury shares or one
/// class as for the company, so there it never answers, not even for a date the other counts leave empty.
/// </summary>
public static class ReportedShareCountFacts
{
    private const string Alias = "shares-outstanding";

    /// <summary>True when <paramref name="concepts"/> is the chain a read of the reported count takes.</summary>
    public static bool IsFamily(IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts) =>
        FinancialConceptAliases.TryResolveReported(Alias, out var family)
        && ReferenceEquals(family, concepts);

    /// <summary>
    /// <paramref name="facts"/>, of any number of issuers, without the note counts of an issuer that states a cover-page
    /// or balance-sheet count anywhere in its history, by share class included.
    /// </summary>
    public static async Task<List<FinancialFact>> Read(
        FinancialFactRepository factRepository,
        FinancialConceptRepository conceptRepository,
        List<FinancialFact> facts,
        CancellationToken cancellationToken = default
    )
    {
        FinancialConceptAliases.TryResolve(Alias, out var counted);
        FinancialConceptAliases.TryResolveReported(Alias, out var reported);
        var concepts = (
            await conceptRepository.Resolve(
                reported.Select(concept => concept.Taxonomy).Distinct().ToList(),
                reported.Select(concept => concept.Tag).Distinct().ToList(),
                cancellationToken
            )
        ).ToLookup(concept =>
            counted.Any(line => line.Taxonomy == concept.Taxonomy && line.Tag == concept.Tag)
        );
        var countIds = concepts[true].Select(concept => concept.Id).ToList();
        var noteIds = concepts[false]
            .Where(concept => concept.Taxonomy == FactTaxonomy.IfrsFull)
            .Select(concept => concept.Id)
            .ToHashSet();
        var noted = facts
            .Where(fact => noteIds.Contains(fact.FinancialConceptId))
            .Select(fact => fact.EquityIssuerId)
            .Distinct()
            .ToList();
        if (noted.Count == 0 || countIds.Count == 0)
            return facts;

        var countedElsewhere = await factRepository
            .GetByIssuerIds(noted)
            .Where(fact => countIds.Contains(fact.FinancialConceptId))
            .Select(fact => fact.EquityIssuerId)
            .Distinct()
            .ToListAsync(cancellationToken);
        return facts
            .Where(fact =>
                !noteIds.Contains(fact.FinancialConceptId)
                || !countedElsewhere.Contains(fact.EquityIssuerId)
            )
            .ToList();
    }
}
