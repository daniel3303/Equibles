using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Reads which replaced numbers are to be watched and what follows each: the candidates with a chain,
/// and the aliases a proof stands behind.
/// </summary>
[Service]
public class LateCusipSeriesReader(
    CusipHandoverCandidateRepository candidates,
    CusipHandoverVerdictRepository verdicts,
    FailToDeliverCusipSpanRepository spans,
    LateCusipSeriesRepository series,
    EquityIssuerRepository issuers
)
{
    /// <summary>The issuers with a number to watch or one watched so far.</summary>
    /// <param name="only">One issuer; null reads all.</param>
    public async Task<List<LateCusipIssuer>> Load(Guid? only, CancellationToken cancellationToken)
    {
        var covered = Covered();
        var proven = Proven();
        // An inactive series may still hold decisions from before the candidate closed.
        var watched = series
            .GetAll()
            .Where(row =>
                row.IsActive
                || candidates
                    .GetAll()
                    .Any(candidate =>
                        candidate.ClosedOn == null
                        && candidate.EquityIssuerId == row.EquityIssuerId
                        && candidate.Cusip == row.Cusip
                    )
            );
        if (only is { } issuerId)
        {
            covered = covered.Where(row => row.EquityIssuerId == issuerId);
            proven = proven.Where(row => row.EquityIssuerId == issuerId);
            watched = watched.Where(row => row.EquityIssuerId == issuerId);
        }
        var ids = await covered
            .Select(row => row.EquityIssuerId)
            .Union(proven.Select(row => row.EquityIssuerId))
            .Union(watched.Select(row => row.EquityIssuerId))
            .ToListAsync(cancellationToken);

        var coveredIds = (
            await covered.Select(row => row.Id).ToListAsync(cancellationToken)
        ).ToHashSet();
        var offered = (
            await candidates
                .GetAll()
                .AsNoTracking()
                .Where(row => ids.Contains(row.EquityIssuerId) && row.ClosedOn == null)
                .Select(row => new
                {
                    row.Id,
                    row.EquityIssuerId,
                    row.Cusip,
                    row.LastSettledOn,
                    row.QuarterBefore,
                    row.QuarterAfter,
                    row.ChainCusips,
                    row.ChainStartsOn,
                })
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.EquityIssuerId);
        var aliases = (
            await proven
                .Select(row => new
                {
                    row.EquityIssuerId,
                    Cusip = row.Cusip.ToUpper(),
                    row.LastSettledOn,
                })
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.EquityIssuerId);
        var hops = (
            await verdicts
                .GetDocumentedHandovers()
                .AsNoTracking()
                .Where(row => ids.Contains(row.EquityIssuerId))
                .Select(row => new
                {
                    row.EquityIssuerId,
                    row.Cusip,
                    row.ListedTicker,
                    row.LastSettledOn,
                    row.NextCusip,
                    row.NextStartsOn,
                })
                .ToListAsync(cancellationToken)
        ).ToLookup(
            row => (row.EquityIssuerId, row.Cusip),
            row => new CusipHandoverHop(
                TickerNormalizer.ArchiveSymbol(row.ListedTicker),
                row.NextCusip,
                row.NextStartsOn,
                row.LastSettledOn
            )
        );
        var stored = (
            await series
                .GetAll()
                .AsNoTracking()
                .Where(row => ids.Contains(row.EquityIssuerId))
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.EquityIssuerId);
        var held = await LoadHeld(ids, cancellationToken);
        var mainLines = await issuers
            .GetIssuerRows()
            .AsNoTracking()
            .Where(issuer => ids.Contains(issuer.Id))
            .Select(issuer => new
            {
                issuer.Id,
                UsEquityDirectory.MainLine(issuer).Ticker,
                UsEquityDirectory.MainLine(issuer).Security.Cusip,
            })
            .ToListAsync(cancellationToken);

        return mainLines
            .OrderBy(issuer => issuer.Id)
            .Select(issuer => new LateCusipIssuer
            {
                Id = issuer.Id,
                MainSymbol =
                    issuer.Ticker == null ? null : TickerNormalizer.ArchiveSymbol(issuer.Ticker),
                MainCusip = issuer.Cusip?.ToUpperInvariant(),
                OwnCusips = held[issuer.Id].Order(StringComparer.Ordinal).ToList(),
                // Promotion can precede the next candidate sweep. The current number is no longer
                // a predecessor, even for the purpose of retiring a watch.
                Candidates = offered[issuer.Id]
                    .Where(row =>
                        !string.Equals(row.Cusip, issuer.Cusip, StringComparison.OrdinalIgnoreCase)
                    )
                    .OrderBy(row => row.Cusip, StringComparer.Ordinal)
                    .Select(row => new LateCusipIssuer.Candidate(
                        row.Cusip,
                        // Without a dated chain the live number at each quarter-end is unknown.
                        coveredIds.Contains(row.Id)
                        && ChainedCusip.Read(row.ChainCusips, row.ChainStartsOn)
                            is { Count: > 0 } chain
                            ? new LateCusipCandidate(
                                row.Cusip,
                                row.LastSettledOn,
                                row.QuarterBefore,
                                row.QuarterAfter,
                                chain
                            )
                            : null
                    ))
                    .ToList(),
                Aliases = aliases[issuer.Id]
                    .OrderBy(row => row.Cusip, StringComparer.Ordinal)
                    .Select(row => new LateCusipIssuer.Alias(
                        row.Cusip,
                        row.LastSettledOn,
                        hops[(issuer.Id, row.Cusip)]
                            .OrderBy(hop => hop.Symbol, StringComparer.Ordinal)
                            .ToList()
                    ))
                    .ToList(),
                Series = stored[issuer.Id].ToList(),
            })
            .Where(issuer => issuer.IsWatched)
            .ToList();
    }

    /// <summary>How many aliases no writer judged, which are not watched.</summary>
    public Task<int> CountUnjudgedAliases(CancellationToken cancellationToken) =>
        issuers.GetCusipAliases().CountAsync(row => row.ProofKind == null, cancellationToken);

    /// <summary>The numbers to watch, each with its dates, its chain and how far that is known.</summary>
    public async Task<List<Target>> FindTargets(
        IReadOnlyCollection<LateCusipIssuer> watched,
        CancellationToken cancellationToken
    )
    {
        // An alias is proven only once the fails archive was read whole, and its days only widen.
        var archive = new CusipSpanArchive(
            watched.All(issuer => issuer.Aliases.Count == 0)
                ? []
                : await spans
                    .GetAll()
                    .AsNoTracking()
                    .Select(span => new CusipSpan(
                        span.Cusip,
                        span.Symbol,
                        span.FirstSettledOn,
                        span.LastSettledOn
                    ))
                    .ToListAsync(cancellationToken)
        );
        return watched.SelectMany(issuer => FindTargets(issuer, archive)).ToList();
    }

    private static IEnumerable<Target> FindTargets(LateCusipIssuer issuer, CusipSpanArchive archive)
    {
        var walk = new CusipChainWalk(
            archive,
            issuer.MainSymbol,
            issuer.MainCusip,
            issuer.OwnCusips.Concat(issuer.Candidates.Select(candidate => candidate.Cusip))
        );
        // A number that was just recorded can still be offered until the next list of candidates.
        var converted = issuer
            .Aliases.Select(alias => alias.Cusip)
            .ToHashSet(StringComparer.Ordinal);
        foreach (
            var candidate in issuer.Candidates.Where(row =>
                row.Covered != null && !converted.Contains(row.Cusip)
            )
        )
            yield return new Target(issuer.Id, candidate.Cusip, candidate.Covered, null);
        foreach (var alias in issuer.Aliases)
        {
            var stored = issuer.Series.SingleOrDefault(series => series.Cusip == alias.Cusip);
            var chain = ConvertedCusipChain.Read(
                alias.Cusip,
                stored == null ? [] : ChainedCusip.Read(stored.ChainCusips, stored.ChainStartsOn),
                alias.Hops,
                walk,
                issuer.MainCusip,
                stored?.LastSettledOn,
                alias.LastSettledOn
            );
            yield return new Target(issuer.Id, alias.Cusip, chain.Dated(alias.Cusip), chain);
        }
    }

    private IQueryable<Sec.Data.Models.CusipHandoverCandidate> Covered() =>
        candidates
            .GetAll()
            .AsNoTracking()
            // An older writer can downgrade the candidate without clearing its stored chain.
            .Where(row =>
                row.ClosedOn == null
                && !row.IsNotCommon
                && row.NextCusip != null
                && row.RuleVersion == UnrecordedCusipRule.Version
            );

    // The main share's own number is not a replaced one, whatever alias repeats it.
    private IQueryable<EquityIssuerCusipAlias> Proven() =>
        issuers
            .GetCusipAliases()
            .AsNoTracking()
            .Where(row =>
                row.ProofKind != null
                && row.ProofKind != CusipHandoverProof.SameNumber
                && (
                    UsEquityDirectory.MainLine(row.Issuer).Security.Cusip == null
                    || UsEquityDirectory.MainLine(row.Issuer).Security.Cusip.ToUpper()
                        != row.Cusip.ToUpper()
                )
            );

    private async Task<ILookup<Guid, string>> LoadHeld(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        var held = await issuers
            .GetCusipAliases()
            .Where(row => ids.Contains(row.EquityIssuerId))
            .Select(row => new { row.EquityIssuerId, Cusip = row.Cusip.ToUpper() })
            .Union(
                issuers
                    .GetListedCusips()
                    .Where(row => ids.Contains(row.EquityIssuerId))
                    .Select(row => new { row.EquityIssuerId, Cusip = row.Cusip.ToUpper() })
            )
            .Union(
                issuers
                    .GetSecurities()
                    .Where(row => ids.Contains(row.EquityIssuerId) && row.Cusip != null)
                    .Select(row => new { row.EquityIssuerId, Cusip = row.Cusip.ToUpper() })
            )
            .ToListAsync(cancellationToken);
        return held.ToLookup(row => row.EquityIssuerId, row => row.Cusip);
    }

    public sealed record Target(
        Guid IssuerId,
        string Cusip,
        LateCusipCandidate Number,
        ConvertedCusipChain Conversion
    )
    {
        public bool IsConverted => Conversion != null;
        public LateCusipChainStatus Status => Conversion?.Status ?? LateCusipChainStatus.Complete;
    }
}
