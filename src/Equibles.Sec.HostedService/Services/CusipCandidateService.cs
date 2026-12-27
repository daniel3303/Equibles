using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Keeps the list of numbers no record holds that an issuer's own evidence leads to
/// (<see cref="UnrecordedCusipRule"/>). It reads stored evidence and writes its own table only.
/// </summary>
[Service]
public class CusipCandidateService(
    CusipHandoverEvidenceLoader loader,
    CusipHandoverCandidateRepository candidates,
    EquityIssuerTickerEvidenceRepository statements,
    BeneficialOwnershipFilingDetailRepository ownershipFilings,
    InstitutionalHoldingRepository holdings,
    BackfillStateRepository states,
    TimeProvider timeProvider,
    ILogger<CusipCandidateService> logger
)
{
    private const int SymbolsPerQuery = 900;
    private const int NumbersPerTitleQuery = 20;
    private const int TitlePositionsPerNumber = 2000;

    /// <summary>
    /// Finds the candidates again and stores what differs, so no change of the archive or of an
    /// identity has to be noticed first.
    /// </summary>
    public async Task Refresh(CancellationToken cancellationToken)
    {
        // A half-read archive makes a stretch look ended.
        var cursor = await states.GetByName(FtdImportService.ListedCusipSettlementCursorName);
        if (cursor?.Floor == null || !FtdImportService.IsArchiveReadThrough(cursor.Floor.Value))
        {
            logger.LogInformation("CUSIP candidates: the fails archive is not read whole, waiting");
            return;
        }

        var directory = await loader.LoadDirectory(cancellationToken);
        var rule = new UnrecordedCusipRule(
            directory.Archive,
            directory.Issuers.ToDictionary(
                entry => entry.Key,
                entry => (entry.Value.MainTicker, entry.Value.MainCusip)
            ),
            directory.OwnCusips,
            directory.CusipHolders
        );
        var found = rule.Find(await LoadStatements(rule.Symbols, cancellationToken));
        var classes = await ReadClasses(directory, found, cancellationToken);

        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var stored = await candidates
            .GetAll()
            .ToDictionaryAsync(row => (row.EquityIssuerId, row.Cusip), cancellationToken);
        var added = 0;
        foreach (var number in found)
        {
            if (!stored.Remove((number.IssuerId, number.Cusip), out var row))
            {
                row = new CusipHandoverCandidate
                {
                    EquityIssuerId = number.IssuerId,
                    Cusip = number.Cusip,
                    FirstSeenOn = today,
                };
                candidates.Add(row);
                added++;
            }
            Describe(row, number, classes[(number.IssuerId, number.Cusip)], today);
        }
        var closed = stored.Values.Where(row => row.ClosedOn == null).ToList();
        foreach (var row in closed)
        {
            row.ClosedOn = today;
            row.ClosedReason = directory.CusipHolders.Contains(row.Cusip)
                ? CusipCandidateClosure.Recorded
                : CusipCandidateClosure.NoLongerOffered;
        }
        await candidates.SaveChanges();
        candidates.ClearChangeTracker();

        var notCommon = classes.Values.Count(reading => reading.IsRead && !reading.IsCommon);
        logger.LogInformation(
            "CUSIP candidates: {Open} open, {NotCommon} of them not common stock, {Added} new, {Closed} closed",
            found.Count,
            notCommon,
            added,
            closed.Count
        );
    }

    private static void Describe(
        CusipHandoverCandidate row,
        UnrecordedCusip number,
        CusipClassReading reading,
        DateOnly today
    )
    {
        row.Symbol = number.Symbol;
        row.IsStated = number.IsStated;
        row.IsContinued = number.IsContinued;
        row.FirstSettledOn = number.FirstSettledOn;
        row.LastSettledOn = number.LastSettledOn;
        row.NextCusip = number.NextCusip;
        row.NextStartsOn = number.NextStartsOn;
        row.NextCusipAtQuarterAfter = number.NextCusipAtQuarterAfter;
        row.QuarterBefore = number.QuarterBefore;
        row.QuarterAfter = number.QuarterAfter;
        if (!row.ComparedCusips.SequenceEqual(number.ComparedCusips))
            row.ComparedCusips = [.. number.ComparedCusips];
        row.OldClass = reading.Describe();
        row.IsNotCommon = reading.IsRead && !reading.IsCommon;
        row.RuleVersion = UnrecordedCusipRule.Version;
        row.LastSeenOn = today;
        row.ClosedOn = null;
        row.ClosedReason = null;
    }

    // The archive spells every symbol without separators, so a statement that has one ("BRK-B")
    // cannot be asked for by the archive's spelling and is matched here.
    private async Task<ILookup<string, (Guid IssuerId, DateOnly FiledOn)>> LoadStatements(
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

    private async Task<Dictionary<(Guid IssuerId, string Cusip), CusipClassReading>> ReadClasses(
        CusipHandoverDirectory directory,
        IReadOnlyList<UnrecordedCusip> found,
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
        CusipClassReading Read(UnrecordedCusip number) =>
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
