using System.Collections.Concurrent;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using static Equibles.Sec.Repositories.MovedSymbolFacts;

namespace Equibles.Holdings.HostedService.Services;

// The numbers MovedSymbolRule proves. Each moves with its positions in one transaction, under the
// locks a fund's transfer takes.
public partial class ListedCusipTransferService
{
    // What was already said, for the life of the process: the service itself is scoped and the
    // pass runs every cycle.
    private static readonly ConcurrentDictionary<string, byte> Said = new();

    /// <summary>One proven number and what the pass read of it before it took any lock.</summary>
    private sealed record ProvenNumber(
        RecordedNumber Number,
        MovedSymbolVerdict Verdict,
        string ToIssuerName
    )
    {
        public Guid ToIssuerId => Verdict.ToIssuerId!.Value;
    }

    private sealed record NumberMove(int Positions, int Queued, int Occupied);

    /// <summary>Where a number's positions go, and the label an import would give them there.</summary>
    /// <param name="Ticker">The claim's symbol, spelled as the destination lists it.</param>
    /// <param name="Label">The positions' label: none when the symbol is the main one.</param>
    private sealed record Destination(Guid IssuerId, string Ticker, string Label)
    {
        // A position of the main symbol can still carry it as a label until labels converge.
        public string[] Labels => Label == null ? [null, Ticker] : [Label];
    }

    private sealed record StoredPosition(
        Guid Id,
        string AccessionNumber,
        string Cik,
        DateOnly FilingDate,
        bool IsAmendment,
        long Value,
        int Lines,
        PositionKey Key
    )
    {
        public HoldingsReplayQueue.Filing Filing => new(AccessionNumber, Cik, FilingDate);

        public bool CanBeImportedAgain => Key.FilingType == FilingType.Form13F && Filing.CanBeRead;
    }

    private sealed record PositionKey(
        Guid InstitutionalHolderId,
        DateOnly ReportDate,
        ShareType ShareType,
        OptionType? OptionType,
        FilingType FilingType
    );

    private async Task<Result> MoveNumbersOfMovedSymbols(CancellationToken cancellationToken)
    {
        List<ProvenNumber> proven;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            if (dbContext.Database.IsRelational())
                dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
            proven = await JudgeNumbers(dbContext, cancellationToken);
        }
        if (proven.Count == 0)
            return new Result(0, 0, 0, 0);

        var merges = await CountMerges(proven, cancellationToken);
        var labels = await ReadLabels(proven, cancellationToken);
        var destinations = new HashSet<(Guid, string)>();
        var claims = 0;
        var positions = 0;
        var queued = 0;
        var occupied = 0;
        var failed = 0;
        foreach (
            var number in proven
                .OrderBy(number => number.ToIssuerId)
                .ThenBy(number => number.Verdict.Symbol, StringComparer.Ordinal)
                .ThenBy(number => number.Verdict.FirstSettledOn)
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (symbol, cusip) = (number.Verdict.Symbol, number.Number.Cusip);
            NumberMove moved;
            try
            {
                moved = await MoveNumber(number, proven, merges, labels, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Its transaction rolled back whole, so the next cycle retries the number.
                failed++;
                _logger.LogWarning(
                    exception,
                    "Moved symbols: {Symbol} {Cusip} was not moved",
                    symbol,
                    cusip
                );
                continue;
            }
            if (moved == null)
            {
                _logger.LogWarning(
                    "Moved symbols: {Symbol} {Cusip} was not moved, the stored facts changed since the pass read them",
                    symbol,
                    cusip
                );
                continue;
            }
            if (moved.Occupied > 0)
            {
                occupied += moved.Occupied;
                if (Said.TryAdd($"occupied|{number.Number.EquityIssuerId}|{cusip}", 0))
                    _logger.LogWarning(
                        "Moved symbols: {Symbol} {Cusip} stays on {Issuer}, {Occupied} stored position(s) could not follow it to {ToIssuer}",
                        symbol,
                        cusip,
                        number.Number.IssuerName,
                        moved.Occupied,
                        number.ToIssuerName
                    );
                continue;
            }
            destinations.Add((number.ToIssuerId, symbol));
            claims++;
            positions += moved.Positions;
            queued += moved.Queued;
            _logger.LogWarning(
                "Moved symbols: {Symbol} {Cusip} moved from {Issuer} to {ToIssuer} ({Proof}) with {Positions} stored position(s), {Queued} filing(s) queued for another import",
                symbol,
                cusip,
                number.Number.IssuerName,
                number.ToIssuerName,
                number.Verdict.Proof,
                moved.Positions,
                moved.Queued
            );
        }
        if (claims > 0)
            _logger.LogWarning(
                "Moved symbols: {Claims} number(s) of {Funds} listing(s) moved to the issuer they belong to, {Positions} stored position(s) with them, {Queued} filing(s) queued for another import",
                claims,
                destinations.Count,
                positions,
                queued
            );
        return new Result(destinations.Count, claims, positions, occupied, failed, queued);
    }

    private async Task<List<ProvenNumber>> JudgeNumbers(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var facts = await MovedSymbolNumbers.Load(dbContext, null, cancellationToken);
        var recorded = facts.Numbers.ToLookup(number => number.Cusip);
        var proven = new List<(RecordedNumber Number, MovedSymbolVerdict Verdict)>();
        var refused = new List<(RecordedNumber Number, string Symbol, string Reason)>();
        foreach (var number in facts.Numbers)
        {
            var verdict = MovedSymbolRule.Decide(facts, number.Cusip, number.EquityIssuerId);
            if (verdict == null)
                continue;
            if (verdict.Proof != null)
            {
                // One number names one security; with two records nothing says which to move.
                if (recorded[number.Cusip].Count() > 1)
                    refused.Add((number, verdict.Symbol, "RecordedMoreThanOnce"));
                else
                    proven.Add((number, verdict));
            }
            // A number of a fund that changed trust names the old trust in its reports for good, so
            // one already with its owner would read as refused.
            else if (
                MovedSymbolRule.ConcernsAnotherIssuer(facts, verdict, number.EquityIssuerId)
                && MovedSymbolRule.OwnerOf(facts, number.Cusip) != number.EquityIssuerId
            )
                refused.Add((number, verdict.Symbol, verdict.Refusal.ToString()));
        }
        LogRefused(refused);

        var ownerIds = proven.Select(number => number.Verdict.ToIssuerId.Value).Distinct().ToList();
        var names = await dbContext
            .Set<EquityIssuer>()
            .Where(issuer => ownerIds.Contains(issuer.Id))
            .Select(issuer => new { issuer.Id, issuer.Name })
            .ToDictionaryAsync(issuer => issuer.Id, issuer => issuer.Name, cancellationToken);
        return
        [
            .. proven.Select(number => new ProvenNumber(
                number.Number,
                number.Verdict,
                names.GetValueOrDefault(number.Verdict.ToIssuerId.Value)
            )),
        ];
    }

    // One warning per reason, naming only the numbers not named before.
    private void LogRefused(List<(RecordedNumber Number, string Symbol, string Reason)> refused)
    {
        foreach (
            var reason in refused
                .Where(row =>
                    Said.TryAdd($"{row.Reason}|{row.Number.EquityIssuerId}|{row.Number.Cusip}", 0)
                )
                .GroupBy(row => row.Reason)
        )
            _logger.LogWarning(
                "Moved symbols: {Count} number(s) of a symbol another issuer uses stay where they are, {Reason}: {Numbers}",
                reason.Count(),
                reason.Key,
                string.Join(
                    ", ",
                    reason
                        .Select(row =>
                            $"{row.Symbol} {row.Number.Cusip} on {row.Number.IssuerName}"
                        )
                        .Order(StringComparer.Ordinal)
                )
            );
    }

    // The claims today's other rule would send to an issuer the moved-symbol rule says is not theirs.
    private static async Task<HashSet<Guid>> GivenToAnotherIssuer(
        EquiblesFinancialDbContext dbContext,
        List<ListedCusipTransferCandidate> candidates,
        CancellationToken cancellationToken
    )
    {
        if (candidates.Count == 0)
            return [];
        var facts = await MovedSymbolNumbers.Load(
            dbContext,
            [.. candidates.Select(candidate => candidate.Cusip)],
            cancellationToken
        );
        return
        [
            .. candidates
                .Where(candidate =>
                    MovedSymbolRule.OwnerOf(facts, candidate.Cusip.ToUpperInvariant()) is { } owner
                    && owner != candidate.ToIssuerId
                )
                .Select(candidate => candidate.EvidenceId),
        ];
    }

    private async Task<Dictionary<Guid, int>> CountMerges(
        List<ProvenNumber> proven,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        return await CountMerges(
            dbContext,
            [.. proven.SelectMany(IssuersOf).Distinct()],
            cancellationToken
        );
    }

    private static async Task<Dictionary<Guid, int>> CountMerges(
        EquiblesFinancialDbContext dbContext,
        Guid[] issuerIds,
        CancellationToken cancellationToken
    ) =>
        await dbContext
            .Set<EquityIssuerMerge>()
            .Where(merge => issuerIds.Contains(merge.SurvivingIssuerId))
            .GroupBy(merge => merge.SurvivingIssuerId)
            .Select(survivor => new { survivor.Key, Count = survivor.Count() })
            .ToDictionaryAsync(row => row.Key, row => row.Count, cancellationToken);

    private static Guid[] IssuersOf(ProvenNumber number) =>
        [number.Number.EquityIssuerId, number.ToIssuerId];

    // Every label a number's positions carry on either issuer. No index reaches a CUSIP under an
    // unknown label, so each issuer is read once, outside the locks: an import never writes a new
    // stray label, and a merge that could bring one is counted again under them.
    private async Task<ILookup<(Guid IssuerId, string Cusip), string>> ReadLabels(
        List<ProvenNumber> proven,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        if (dbContext.Database.IsRelational())
            dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        var found = new List<(Guid IssuerId, string Cusip, string Label)>();
        foreach (
            var issuer in proven
                .SelectMany(number =>
                    IssuersOf(number).Select(issuerId => (IssuerId: issuerId, number.Number.Cusip))
                )
                .Distinct()
                .GroupBy(pair => pair.IssuerId, pair => pair.Cusip)
        )
        {
            var cusips = issuer.ToList();
            var labels = await dbContext
                .Set<InstitutionalHolding>()
                .Where(holding =>
                    holding.EquityIssuerId == issuer.Key && cusips.Contains(holding.Cusip.ToUpper())
                )
                .Select(holding => new { Cusip = holding.Cusip.ToUpper(), holding.ListedTicker })
                .Distinct()
                .ToListAsync(cancellationToken);
            found.AddRange(labels.Select(row => (issuer.Key, row.Cusip, row.ListedTicker)));
        }
        return found.ToLookup(row => (row.IssuerId, row.Cusip), row => row.Label);
    }

    // Null when the proof, read again under the locks, no longer stands.
    private async Task<NumberMove> MoveNumber(
        ProvenNumber move,
        List<ProvenNumber> proven,
        Dictionary<Guid, int> mergesSeen,
        ILookup<(Guid IssuerId, string Cusip), string> labels,
        CancellationToken cancellationToken
    )
    {
        var number = move.Number;
        var fromIssuerId = number.EquityIssuerId;
        var issuerIds = IssuersOf(move);
        // One scope per number: a failure leaves no tracked state for the next.
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));

        // The CUSIP identity lock first, then the issuers in id order, as every other writer.
        await using var transaction = await issuers.BeginCusipIdentityWrite(cancellationToken);
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT "Id" FROM "EquityIssuer" WHERE "Id" = ANY ({issuerIds})
            ORDER BY "Id" FOR NO KEY UPDATE
            """,
            cancellationToken
        );
        var facts = await MovedSymbolNumbers.Load(dbContext, [number.Cusip], cancellationToken);
        if (
            facts.Numbers.ToList() is not [var current]
            || current.Id != number.Id
            || current.HeldAs != number.HeldAs
            || current.EquityIssuerId != fromIssuerId
            || MovedSymbolRule.Decide(facts, number.Cusip, fromIssuerId)
                is not { Proof: not null } verdict
            || verdict.ToIssuerId != move.ToIssuerId
            || verdict.Symbol != move.Verdict.Symbol
        )
            return null;
        var merges = await CountMerges(dbContext, issuerIds, cancellationToken);
        if (issuerIds.Any(id => merges.GetValueOrDefault(id) != mergesSeen.GetValueOrDefault(id)))
            return null;

        var destination = DestinationOf(facts, verdict);
        // A position of the number the owner already holds under another label would sit beside a
        // moved one, and a replay would meet two and refuse the filing.
        var strays = 0;
        foreach (
            var label in labels[(destination.IssuerId, number.Cusip)]
                .Append(null)
                .Distinct()
                .Except(destination.Labels)
        )
            strays += await Positions(dbContext, destination.IssuerId, label)
                .CountAsync(holding => holding.Cusip.ToUpper() == number.Cusip, cancellationToken);
        if (strays > 0)
            return new NumberMove(0, 0, strays);

        var stored = new List<StoredPosition>();
        foreach (
            var label in labels[(fromIssuerId, number.Cusip)]
                .Append(number.ListedTicker)
                .Append(null)
                .Distinct()
        )
            stored.AddRange(
                await Project(
                        Positions(dbContext, fromIssuerId, label)
                            .Where(holding => holding.Cusip.ToUpper() == number.Cusip)
                    )
                    .ToListAsync(cancellationToken)
            );
        var dates = stored.Select(position => position.Key.ReportDate).Distinct().ToList();
        var held = new Dictionary<PositionKey, StoredPosition>();
        foreach (var label in destination.Labels)
        foreach (
            var position in await Project(
                    Positions(dbContext, destination.IssuerId, label)
                        .Where(holding => dates.Contains(holding.ReportDate))
                )
                .ToListAsync(cancellationToken)
        )
            held.TryAdd(position.Key, position);

        // A manager can list both numbers of the fund in the quarter of the change. The owner has
        // room for one position, so the old one goes and its filing is imported again, which adds
        // the two up.
        var moving = new List<StoredPosition>();
        var removed = new List<StoredPosition>();
        var replays = new List<HoldingsReplayQueue.Filing>();
        var blocked = 0;
        foreach (var position in stored)
        {
            if (held.TryAdd(position.Key, position))
            {
                moving.Add(position);
                continue;
            }
            var other = held[position.Key];
            if (!position.CanBeImportedAgain || !other.CanBeImportedAgain)
                blocked++;
            removed.Add(position);
            replays.Add(position.Filing);
            replays.Add(other.Filing);
        }
        if (blocked > 0)
            return new NumberMove(0, 0, blocked);

        if (!await Record(dbContext, number, verdict, destination, cancellationToken))
            return null;
        await RemovePositions(dbContext, removed, cancellationToken);
        await Relocate(dbContext, moving, destination, cancellationToken);
        replays.AddRange(
            await MergedWithStayingNumbers(
                dbContext,
                move,
                proven,
                verdict.FirstSettledOn,
                moving,
                cancellationToken
            )
        );
        var queued = await HoldingsReplayQueue.Enqueue(dbContext, replays, cancellationToken);
        // The move and its rebuild intent commit together, as a fund's transfer.
        await HoldingsRollupRefresher.MarkAumSnapshotsDirty(dbContext, dates, cancellationToken);
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);
        return new NumberMove(moving.Count, queued, 0);
    }

    // An import labels a position with its claim's symbol, or with nothing when that symbol is the
    // issuer's main one.
    private static Destination DestinationOf(MovedSymbolFacts facts, MovedSymbolVerdict verdict)
    {
        var issuerId = verdict.ToIssuerId!.Value;
        var listings = facts
            .Listings(verdict.Symbol)
            .Where(listing => listing.EquityIssuerId == issuerId)
            .ToList();
        var ticker = listings
            .OrderByDescending(listing => listing.Active && listing.IsReferenceListed)
            .ThenByDescending(listing => listing.Active)
            .ThenBy(listing => listing.Ticker, StringComparer.Ordinal)
            .First()
            .Ticker;
        var isMain = listings.Any(listing => listing.IsPresentation && listing.Ticker == ticker);
        return new Destination(issuerId, ticker, isMain ? null : ticker);
    }

    // One label at a time, so an index serves the read whether or not there is a label.
    private static IQueryable<InstitutionalHolding> Positions(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        string label
    ) =>
        dbContext
            .Set<InstitutionalHolding>()
            .Where(holding => holding.EquityIssuerId == issuerId && holding.ListedTicker == label);

    private static IQueryable<StoredPosition> Project(IQueryable<InstitutionalHolding> holdings) =>
        holdings.Select(holding => new StoredPosition(
            holding.Id,
            holding.AccessionNumber,
            holding.InstitutionalHolder.Cik,
            holding.FilingDate,
            holding.IsAmendment,
            holding.Value,
            holding.ManagerEntries.Count,
            new PositionKey(
                holding.InstitutionalHolderId,
                holding.ReportDate,
                holding.ShareType,
                holding.OptionType,
                holding.FilingType
            )
        ));

    // Takes the number off its old record and claims it for the destination, dated by the archive.
    private static async Task<bool> Record(
        EquiblesFinancialDbContext dbContext,
        RecordedNumber number,
        MovedSymbolVerdict verdict,
        Destination destination,
        CancellationToken cancellationToken
    )
    {
        if (number.HeldAs == HeldAs.ListedClaim)
            return await dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "EquityListingCusipEvidence"
                    SET "EquityIssuerId" = {destination.IssuerId}, "ListedTicker" = {destination.Ticker},
                        "FirstSettledOn" = {verdict.FirstSettledOn},
                        "LastSettledOn" = {verdict.LastSettledOn}
                    WHERE "Id" = {number.Id}
                    """,
                    cancellationToken
                ) == 1;

        // An ISIN spells the CUSIP inside it, so one that names this number leaves with it.
        var released =
            number.HeldAs == HeldAs.Security
                ? await dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "EquitySecurity"
                    SET "Cusip" = NULL,
                        "Isin" = CASE WHEN substr("Isin", 3, 9) = {number.Cusip} THEN NULL ELSE "Isin" END
                    WHERE "Id" = {number.Id}
                    """,
                    cancellationToken
                )
                : await dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    DELETE FROM "EquityIssuerCusipAlias" WHERE "Id" = {number.Id}
                    """,
                    cancellationToken
                );
        if (released != 1)
            return false;
        return await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO "EquityListingCusipEvidence"
                    ("Id", "EquityIssuerId", "ListedTicker", "Cusip", "FirstSettledOn",
                     "LastSettledOn", "CreationTime")
                VALUES ({Guid.NewGuid()}, {destination.IssuerId}, {destination.Ticker}, {number.Cusip},
                        {verdict.FirstSettledOn}, {verdict.LastSettledOn}, {DateTime.UtcNow})
                """,
                cancellationToken
            ) == 1;
    }

    private static async Task RemovePositions(
        EquiblesFinancialDbContext dbContext,
        List<StoredPosition> removed,
        CancellationToken cancellationToken
    )
    {
        if (removed.Count == 0)
            return;
        var ids = removed.Select(position => position.Id).ToArray();
        await dbContext
            .Set<InstitutionalHolding>()
            .Where(holding => ids.Contains(holding.Id))
            .ExecuteDeleteAsync(cancellationToken);
        await HoldingsRollupRefresher.WithdrawFromFilings(
            dbContext,
            [
                .. removed.Select(position => new HoldingsRollupRefresher.WithdrawnPosition(
                    position.AccessionNumber,
                    position.Key.InstitutionalHolderId,
                    position.FilingDate,
                    position.Key.ReportDate,
                    position.IsAmendment,
                    position.Key.FilingType,
                    position.Value
                )),
            ],
            cancellationToken
        );
    }

    // Ids, manager entries and filed facts travel unchanged. A position still waiting for a price
    // restarts its retries on the new listing's prices.
    private static async Task Relocate(
        EquiblesFinancialDbContext dbContext,
        List<StoredPosition> moving,
        Destination destination,
        CancellationToken cancellationToken
    )
    {
        var ids = moving.Select(position => position.Id).ToArray();
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "InstitutionalHolding" AS h
            SET "EquityIssuerId" = {destination.IssuerId}, "ListedTicker" = {destination.Label}::text,
                "ValueRetryCount" = CASE WHEN h."ValuePending" THEN 0 ELSE h."ValueRetryCount" END,
                "ValueLastRetryAt" = CASE WHEN h."ValuePending" THEN NULL ELSE h."ValueLastRetryAt" END
            WHERE h."Id" = ANY ({ids})
            """,
            cancellationToken
        );
    }

    // While both numbers sat under one label, an import stored a manager's two lines as one
    // position under either number. Where another number of the label stays behind, only the filing
    // says which shares are whose.
    private static async Task<List<HoldingsReplayQueue.Filing>> MergedWithStayingNumbers(
        EquiblesFinancialDbContext dbContext,
        ProvenNumber move,
        List<ProvenNumber> proven,
        DateOnly firstSettledOn,
        List<StoredPosition> moved,
        CancellationToken cancellationToken
    )
    {
        if (move.Number.HeldAs != HeldAs.ListedClaim)
            return [];
        var (issuerId, label) = (move.Number.EquityIssuerId, move.Number.ListedTicker);
        var leaving = proven
            .Where(other => other.ToIssuerId == move.ToIssuerId)
            .Select(other => other.Number.Id)
            .ToList();
        var anyStays = await dbContext
            .Set<EquityListingCusipEvidence>()
            .AnyAsync(
                claim =>
                    claim.EquityIssuerId == issuerId
                    && claim.ListedTicker == label
                    && !leaving.Contains(claim.Id),
                cancellationToken
            );
        if (!anyStays)
            return [];
        var staying = await Project(
                Positions(dbContext, issuerId, label)
                    .Where(holding =>
                        holding.FilingType == FilingType.Form13F
                        && holding.ReportDate >= firstSettledOn
                        && holding.ManagerEntries.Count > 1
                    )
            )
            .ToListAsync(cancellationToken);
        return
        [
            .. moved
                .Where(position =>
                    position.Key.FilingType == FilingType.Form13F && position.Lines > 1
                )
                .Concat(staying)
                .Select(position => position.Filing),
        ];
    }
}
