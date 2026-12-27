using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;
using static Equibles.Holdings.HostedService.Services.HoldingsCusipArchiveScanner;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>The quantity an applied decision actually contributed to a merged observation.</summary>
internal sealed record LateCoverage(
    string Accession,
    Guid Issuer,
    DateOnly Report,
    string Cusip,
    long Raw,
    long Published,
    string Stored,
    bool Superseded,
    long? RawValue
)
{
    internal static async Task<ILookup<string, LateCoverage>> Load(
        InstitutionalHoldingRepository holdings,
        IEnumerable<string> accessions,
        bool enforce,
        CancellationToken token
    )
    {
        var result = new List<LateCoverage>();
        if (enforce)
            foreach (var batch in accessions.Chunk(500))
                result.AddRange(
                    await holdings
                        .GetAppliedLatePositions()
                        .Where(p => batch.Contains(p.AccessionNumber))
                        .Select(p => new LateCoverage(
                            p.AccessionNumber,
                            p.EquityIssuerId,
                            p.ReportDate,
                            p.Cusip,
                            p.RawShares,
                            p.PublishedShares,
                            p.StoredCusip,
                            p.SupersededBy != null,
                            p.RawValue
                        ))
                        .ToListAsync(token)
                );
        return result.ToLookup(row => row.Accession);
    }

    // Only substitute a group whose source still agrees. A newly filed live leg must
    // be seen by the importer, even when every previously known leg was withheld.
    internal static Filing Adjust(Filing filing, IEnumerable<LateCoverage> applied)
    {
        var expected = filing.Positions.ToDictionary();
        var unread = filing.UnreadCusips.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (
            var group in applied.Where(p => p.Report == filing.ReportDate).GroupBy(p => p.Issuer)
        )
        {
            var legs = group.ToDictionary(p => p.Cusip, StringComparer.OrdinalIgnoreCase);
            var keys = expected
                .Keys.Where(key =>
                    key.ShareType == ShareType.Shares
                    && key.OptionType == null
                    && legs.ContainsKey(key.Cusip)
                )
                .ToList();
            if (keys.Count == 0)
                continue;
            if (keys.Any(key => expected[key] != legs[key.Cusip].Raw))
                return filing with { PositionsRead = false };
            foreach (var key in keys)
            {
                expected.Remove(key);
                // A zero or duplicated share column is deliberately unread to the scanner.
                // Only an exact source match may substitute the importer's repaired amount.
                if (
                    filing.FiledValues.TryGetValue(key, out var value)
                    && value == legs[key.Cusip].RawValue
                    && !filing.Positions.Keys.Any(other => other != key && other.Cusip == key.Cusip)
                )
                    unread.Remove(key.Cusip);
            }
            var active = group.Where(p => !p.Superseded).ToList();
            var total = active.Sum(p => p.Published);
            if (total > 0 && active.FirstOrDefault(p => p.Stored != null) is { } representative)
                expected[new Position(representative.Stored, ShareType.Shares, null)] = total;
        }
        return filing with
        {
            Positions = expected,
            PositionsRead =
                filing.PositionsRead
                || (!filing.IncompleteSource && filing.UnreadCusips.Count > 0 && unread.Count == 0),
        };
    }
}
