using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>What is stored about the replaced numbers of one issuer, as one read found it.</summary>
public sealed class LateCusipIssuer
{
    public required Guid Id { get; init; }

    /// <summary>The issuer's main symbol as the fails archive spells it; null when it has no main line.</summary>
    public string MainSymbol { get; init; }

    public string MainCusip { get; init; }

    /// <summary>Every number the issuer holds, in order.</summary>
    public required IReadOnlyList<string> OwnCusips { get; init; }

    /// <summary>The numbers offered to it.</summary>
    public required IReadOnlyList<Candidate> Candidates { get; init; }

    /// <summary>The proven aliases that name a replaced number.</summary>
    public required IReadOnlyList<Alias> Aliases { get; init; }

    /// <summary>The watched numbers stored so far, active or not.</summary>
    public required List<LateCusipSeries> Series { get; init; }

    /// <summary>
    /// Whether anything asks for a watch or is watched. The rest is not read, so an issuer that stops
    /// being watched leaves the digest too.
    /// </summary>
    public bool IsWatched =>
        Aliases.Count > 0
        || Candidates.Any(candidate => candidate.Covered != null)
        || Series.Any(series =>
            series.IsActive || Candidates.Any(candidate => candidate.Cusip == series.Cusip)
        );

    /// <summary>The same text for the same state, whatever read it.</summary>
    public string Describe() =>
        JsonSerializer.Serialize(
            new
            {
                Id,
                MainSymbol,
                MainCusip,
                OwnCusips,
                Candidates,
                Aliases,
                Series = Series
                    .OrderBy(series => series.Cusip, StringComparer.Ordinal)
                    .Select(series => new
                    {
                        series.Id,
                        series.IsActive,
                        series.IsConverted,
                        series.DecisionVersion,
                    }),
            }
        );

    /// <param name="Covered">Its dates and chain; null when its later positions are not judged.</param>
    public sealed record Candidate(string Cusip, LateCusipCandidate Covered);

    /// <param name="Hops">What the proven verdicts that survive for it say follows.</param>
    public sealed record Alias(
        string Cusip,
        DateOnly? LastSettledOn,
        IReadOnlyList<CusipHandoverHop> Hops
    );
}
