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
                row.Candidate.QuarterBefore,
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
        var confirmed = await Confirmed(issuer, symbol, refused, archive, cancellationToken);
        if (confirmed.Count == 0)
            return null;
        var firstOwn = await holdings
            .Get13FHistoryByListing(issuer, line.Ticker)
            .OrderBy(row => row.ReportDate)
            .Select(row => (DateOnly?)row.ReportDate)
            .FirstOrDefaultAsync(cancellationToken);
        if (firstOwn is not { } first)
            return null;
        var others = confirmed.Keys.ToList();
        var reported = await archiveFilings
            .GetAll()
            .Where(row => others.Contains(row.Cusip) && row.ReportDate < first)
            .Select(row => new { row.Cusip, row.ReportDate })
            .Distinct()
            .ToListAsync(cancellationToken);
        var affected = reported
            .Where(row =>
                TradedAs(
                    symbol,
                    archive.OfCusip(row.Cusip),
                    confirmed[row.Cusip].QuarterBefore,
                    row.ReportDate
                )
            )
            .Select(row => row.ReportDate)
            .Distinct()
            .Count();
        return affected == 0 ? null : new RegistrantGapNotice(line.Ticker, first, affected);
    }

    // Filers also report a number under an earlier symbol of its own, and long after another one took
    // its place. Neither says anything of the issuer's ticker.
    private static bool TradedAs(
        string symbol,
        IReadOnlyList<CusipSpan> spans,
        DateOnly lastQuarter,
        DateOnly quarter
    ) =>
        quarter <= lastQuarter
        && (
            spans.Any(span =>
                span.Symbol == symbol && span.First <= quarter && quarter <= span.Last
            )
            // Nothing fails on most days, so the symbol it was last seen under holds until another.
            || spans.LastOrDefault(span => span.First <= quarter)?.Symbol == symbol
        );

    // The numbers whose other registrant enough filers name, and no other company claims.
    private async Task<Dictionary<string, Refusal>> Confirmed(
        EquityIssuer issuer,
        string symbol,
        IReadOnlyCollection<Refusal> refused,
        CusipSpanArchive archive,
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
            .ToDictionary(row => row.Cusip, StringComparer.Ordinal);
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
        DateOnly QuarterBefore,
        string NextCusip
    );
}
