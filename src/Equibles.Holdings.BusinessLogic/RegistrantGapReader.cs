using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.Repositories;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// Says for an issuer's page whether 13F filings of earlier quarters report its ticker as another
/// company's share. It reads the current verdicts, and nothing a rule only tries out.
/// </summary>
[Service]
public class RegistrantGapReader(
    CusipCandidateVerdictRepository candidateVerdicts,
    CusipHandoverVerdictRepository recordedVerdicts,
    CusipReorgExchangeEvidenceRepository exchanges,
    BeneficialOwnershipFilingDetailRepository ownershipFilings,
    CusipSubjectFilingRepository subjectFilings,
    CusipSubjectReadRepository subjectReads,
    FailToDeliverCusipSpanRepository spans,
    CusipArchiveFilingRepository archiveFilings,
    InstitutionalHoldingRepository holdings,
    EquityIssuerRepository issuers,
    EquityIssuerTickerEvidenceRepository statements
)
{
    private const string UnitedStates = "US";

    /// <summary>The notice for the issuer's main US listing; null when there is nothing to say.</summary>
    public async Task<RegistrantGapNotice> GetNotice(
        Guid equityIssuerId,
        CancellationToken cancellationToken = default
    )
    {
        // Almost every issuer ends here.
        var refused = await candidateVerdicts
            .GetAll()
            .Where(row =>
                row.Candidate.EquityIssuerId == equityIssuerId
                && row.Candidate.ClosedOn == null
                && row.RuleVersion == UnrecordedVerdictRule.Version
                && row.Verdict == CusipHandoverOutcome.Refused
                && OtherRegistrant.Refusals.Contains(row.Reason)
                && row.HandoverPath.StartsWith(OtherRegistrant.SameSymbolPath)
            )
            .Select(row => new Refusal(
                row.Candidate.Cusip,
                row.Candidate.Symbol,
                row.Candidate.LastSettledOn,
                row.NextCusip
            ))
            .ToListAsync(cancellationToken);
        if (refused.Count == 0)
            return null;

        var issuer = await issuers
            .GetAll()
            .FirstOrDefaultAsync(row => row.Id == equityIssuerId, cancellationToken);
        var line = UsEquityDirectory.MainLine(issuer);
        if (line?.MarketCountryCode != UnitedStates || line.Ticker == null)
            return null;
        var symbol = TickerNormalizer.ArchiveSymbol(line.Ticker);
        refused = refused.Where(row => row.Symbol == symbol).ToList();
        // A number recorded since the last pass is the issuer's, whatever that pass said.
        var numbers = refused.Select(row => row.Cusip).ToList();
        var admitted = await recordedVerdicts
            .GetAll()
            .Where(row =>
                row.EquityIssuerId == equityIssuerId
                && numbers.Contains(row.Cusip)
                && row.Verdict == CusipHandoverOutcome.Proven
                && row.WithdrawalProof == null
            )
            .Select(row => row.Cusip)
            .Union(
                issuers
                    .GetCusipAliases()
                    .Where(row =>
                        row.EquityIssuerId == equityIssuerId
                        && numbers.Contains(row.Cusip.ToUpper())
                    )
                    .Select(row => row.Cusip.ToUpper())
            )
            .ToListAsync(cancellationToken);
        refused.RemoveAll(row => admitted.Contains(row.Cusip));
        if (refused.Count == 0)
            return null;

        var confirmed = await Confirmed(issuer, symbol, refused, cancellationToken);
        if (confirmed.Count == 0)
            return null;
        var firstOwn = await holdings
            .Get13FHistoryByListing(issuer, line.Ticker)
            .OrderBy(row => row.ReportDate)
            .Select(row => (DateOnly?)row.ReportDate)
            .FirstOrDefaultAsync(cancellationToken);
        if (firstOwn is not { } first)
            return null;
        var affected = await archiveFilings
            .GetAll()
            .Where(row => confirmed.Contains(row.Cusip) && row.ReportDate < first)
            .Select(row => new { row.Cusip, row.ReportDate })
            .Distinct()
            .ToListAsync(cancellationToken);
        if (affected.Count == 0)
            return null;

        var named = affected.Select(row => row.Cusip).Distinct().ToList();
        var read = await exchanges
            .GetAll()
            .Where(row => row.EquityIssuerId == equityIssuerId && named.Contains(row.Cusip))
            .Select(row => row.Cusip)
            .Distinct()
            .CountAsync(cancellationToken);
        return new RegistrantGapNotice(
            line.Ticker,
            first,
            affected.Select(row => row.ReportDate).Distinct().Count(),
            read < named.Count
        );
    }

    // The numbers whose other registrant enough filers name, and no other company claims.
    private async Task<List<string>> Confirmed(
        EquityIssuer issuer,
        string symbol,
        IReadOnlyCollection<Refusal> refused,
        CancellationToken cancellationToken
    )
    {
        var numbers = refused.Select(row => row.Cusip).ToList();
        var (filings, searched) = await CusipOwnershipFilings.Load(
            ownershipFilings,
            subjectFilings,
            subjectReads,
            numbers,
            refused.ToDictionary(row => row.Cusip, row => row.LastSettledOn),
            cancellationToken
        );
        var archive = new CusipSpanArchive(
            await spans
                .GetAll()
                .Where(span => numbers.Contains(span.Cusip))
                .Select(span => new CusipSpan(
                    span.Cusip,
                    span.Symbol,
                    span.FirstSettledOn,
                    span.LastSettledOn
                ))
                .ToListAsync(cancellationToken)
        );
        var stated = new SymbolStatements();
        foreach (
            var (issuerId, filedOn) in (
                await ArchiveSymbolStatements.Load(
                    statements,
                    new HashSet<string> { symbol },
                    cancellationToken
                )
            )[symbol]
        )
            stated.Add(symbol, issuerId, filedOn);
        var statedBy = refused.ToDictionary(
            row => row.Cusip,
            row => OtherRegistrant.StatedBy(stated, archive, issuer.Id, row.Cusip, symbol)
        );
        var others = statedBy.Values.SelectMany(ids => ids).Distinct().ToList();
        var ciksOf = await CusipHandoverEvidenceLoader
            .InDirectory(issuers.GetIssuerRows())
            .Where(row => others.Contains(row.Id))
            .Select(row => new
            {
                row.Id,
                row.Cik,
                row.SecondaryCiks,
            })
            .ToDictionaryAsync(
                row => row.Id,
                row => Ciks(row.Cik, row.SecondaryCiks),
                cancellationToken
            );
        var proven = await candidateVerdicts
            .GetAll()
            .Where(row =>
                row.Candidate.EquityIssuerId == issuer.Id
                && row.Candidate.ClosedOn == null
                && row.Verdict == CusipHandoverOutcome.Proven
            )
            .Select(row => new OtherRegistrant.ProvenStep(
                row.Candidate.Cusip,
                row.NextCusip,
                row.HandoverPath,
                row.PredecessorCik
            ))
            .ToListAsync(cancellationToken);
        var own = Ciks(issuer.Cik, issuer.SecondaryCiks);
        return refused
            .Where(row =>
                searched.Contains(row.Cusip)
                && OtherRegistrant
                    .Read(
                        filings[row.Cusip].ToList(),
                        row.LastSettledOn,
                        OtherRegistrant.CiksAt(own, proven, row.NextCusip),
                        statedBy[row.Cusip],
                        (issuerId, cik) =>
                            ciksOf.TryGetValue(issuerId, out var ciks) && ciks.Contains(cik)
                    )
                    .IsConfirmed
            )
            .Select(row => row.Cusip)
            .ToList();
    }

    private static IReadOnlySet<string> Ciks(string cik, IEnumerable<string> secondaryCiks) =>
        CusipHandoverIssuer
            .CiksOf(cik, secondaryCiks)
            .Select(value => value.TrimStart('0'))
            .ToHashSet(StringComparer.Ordinal);

    private sealed record Refusal(
        string Cusip,
        string Symbol,
        DateOnly LastSettledOn,
        string NextCusip
    );
}
