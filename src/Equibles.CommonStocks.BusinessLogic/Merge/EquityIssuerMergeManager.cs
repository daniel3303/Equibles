using System.Data;
using System.Data.Common;
using System.Text.Json;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.BusinessLogic.Merge;

/// <summary>
/// Folds a duplicate issuer into the issuer that represents the same company, in one transaction:
/// securities, listings and their ids are kept, every reference follows the survivor, and the
/// retired issuer is deleted last so any reference left behind aborts the merge. A successor fold
/// (<see cref="EquityIssuerMergeRequest.SuccessorFold"/>) additionally joins the retired issuer's
/// listings into the survivor's listings of the same ticker and continues the survivor under the
/// retired issuer's CIK.
/// </summary>
[Service]
public class EquityIssuerMergeManager
{
    public const string IssuerTable = "EquityIssuer";
    public const string IssuerKey = "Id";
    public const string IssuerColumnSuffix = "EquityIssuerId";
    public const string ListingTable = "EquityListing";
    public const string ListingKey = "Id";
    public const string ListingColumnSuffix = "EquityListingId";

    private readonly EquiblesFinancialDbContext _context;
    private readonly EquityIssuerRepository _issuers;
    private readonly IEnumerable<IEquityReferenceRules> _rules;
    private readonly IEnumerable<IEquityListingFoldGuard> _foldGuards;
    private readonly IEnumerable<IEquityIssuerMergeGuard> _mergeGuards;
    private readonly IReadOnlyList<IEquityIssuerMergeWriter> _mergeWriters;

    public EquityIssuerMergeManager(
        EquiblesFinancialDbContext context,
        EquityIssuerRepository issuers,
        IEnumerable<IEquityReferenceRules> rules,
        IEnumerable<IEquityListingFoldGuard> foldGuards = null,
        IEnumerable<IEquityIssuerMergeGuard> mergeGuards = null,
        IEnumerable<IEquityIssuerMergeWriter> mergeWriters = null
    )
    {
        _context = context;
        _issuers = issuers;
        _rules = rules;
        _foldGuards = foldGuards ?? [];
        _mergeGuards = mergeGuards ?? [];
        _mergeWriters = mergeWriters?.ToList() ?? [];
    }

    public EquityReferencePolicy Policy() =>
        RuleFigures(
            CommonEquityReferenceRules.All.Concat(_rules.SelectMany(source => source.Rules)),
            follow: false
        );

    public EquityReferencePolicy ListingPolicy() =>
        new(
            CommonEquityReferenceRules.Listings.Concat(
                _rules.SelectMany(source => source.ListingRules)
            )
        );

    // Figures follow the merge where they stay the company's one source: a successor's come from the same SEC
    // source as the predecessor's, and a survivor holding none takes the retired issuer's. The rule itself stays: a
    // table without a foreign key moves only under one.
    private static EquityReferencePolicy RuleFigures(
        IEnumerable<EquityReferenceRule> rules,
        bool follow
    ) =>
        new(rules.Select(rule => rule.ReportFigures ? rule with { RefuseAnyRow = !follow } : rule));

    /// <summary>Runs the merge; a request that does not execute, or any refusal, rolls everything back.</summary>
    public Task<EquityIssuerMergeReport> Merge(
        EquityIssuerMergeRequest request,
        CancellationToken cancellationToken = default
    )
    {
        if (_context.Database.CurrentTransaction != null)
            throw new InvalidOperationException("An issuer merge owns its transaction.");
        if (_context.ChangeTracker.HasChanges())
            throw new InvalidOperationException(
                "An issuer merge needs a context without pending changes."
            );
        return _context
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                _context.ChangeTracker.Clear();
                var report = new EquityIssuerMergeReport
                {
                    RetiredIssuerId = request.RetiredIssuerId,
                    SurvivingIssuerId = request.SurvivingIssuerId,
                };
                await using var transaction = await _context.Database.BeginTransactionAsync(
                    IsolationLevel.ReadCommitted,
                    cancellationToken
                );
                try
                {
                    await MergeCore(request, report, cancellationToken);
                }
                catch (DbException exception)
                {
                    report.Refusals.Add("The database refused the merge: " + exception.Message);
                }
                if (request.Execute && report.IsClean)
                {
                    await transaction.CommitAsync(cancellationToken);
                    report.Executed = true;
                }
                else
                {
                    await transaction.RollbackAsync(cancellationToken);
                    report.Executed = false;
                }
                _context.ChangeTracker.Clear();
                return report;
            });
    }

    private async Task MergeCore(
        EquityIssuerMergeRequest request,
        EquityIssuerMergeReport report,
        CancellationToken cancellationToken
    )
    {
        var retiredId = request.RetiredIssuerId;
        var survivorId = request.SurvivingIssuerId;
        await _context.Database.ExecuteSqlRawAsync(
            "SET LOCAL lock_timeout = '15s'",
            cancellationToken
        );
        // Directory identity first, then CUSIP identity: the order every other writer that takes both follows.
        await _issuers.BeginDirectoryIdentityWrite(cancellationToken);
        await _issuers.BeginCusipIdentityWrite(cancellationToken);
        // The retired row is locked against new references, the survivor only against concurrent rewrites,
        // both in id order like every other writer that locks several issuers.
        foreach (var id in new[] { retiredId, survivorId }.Distinct().Order())
        {
            if (id == retiredId)
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"EquityIssuer\" WHERE \"Id\" = {retiredId} FOR UPDATE",
                    cancellationToken
                );
            else
                await _issuers.LockIssuersForNoKeyUpdate([survivorId], cancellationToken);
        }

        var issuers = await _context
            .Set<EquityIssuer>()
            .AsNoTracking()
            .Include(issuer => issuer.Securities)
                .ThenInclude(security => security.Listings)
            .Include(issuer => issuer.Presentation)
                .ThenInclude(presentation => presentation.Listing)
            .Where(issuer => issuer.Id == retiredId || issuer.Id == survivorId)
            .ToListAsync(cancellationToken);
        var retired = issuers.SingleOrDefault(issuer => issuer.Id == retiredId);
        var survivor = issuers.SingleOrDefault(issuer => issuer.Id == survivorId);
        await Validate(request, retired, survivor, report, cancellationToken);
        if (!report.IsClean)
            return;

        // One read of the host's rules and of the schema serves the whole issuer pass, so what moves the rows is what
        // was checked.
        var policy = Policy();
        var catalog = await EquityReferenceRekeyer.LoadCatalog(
            _context.Database,
            cancellationToken
        );
        var figures = new EquityReportFigureTables(_context, policy, catalog);
        report.Refusals.AddRange(figures.Defects(request));
        if (!report.IsClean)
            return;
        var through = request.SurvivorFiguresGovernThrough;
        var withdrawn = await figures.Withdraw(
            request,
            report,
            nameAccessions: _mergeWriters.Count > 0,
            cancellationToken
        );

        // The governed range keeps one source: a retired figure the withdrawals did not name would follow into it.
        if (
            through is { } governed
            && await figures.HoldsAnyThrough(retiredId, governed, cancellationToken)
        )
        {
            report.Refusals.Add(
                "The retired issuer keeps figures of a period the survivor's figures govern."
            );
            return;
        }
        await AskGuards(request, report, cancellationToken);
        if (!report.IsClean)
            return;
        if (withdrawn.Count > 0)
            await RunWriters(request, withdrawn, cancellationToken);

        // Checked after the withdrawals: figures left on both sides are two governing sources, which refuse,
        // unless the survivor's govern only the periods before the retired issuer's.
        var figuresFollow =
            request.SuccessorFold
            || through != null
            || !await figures.HoldsAny(survivorId, cancellationToken);
        // The presentation trigger rejects a security move while the retired presentation selects it.
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM \"EquityIssuerPresentation\" WHERE \"EquityIssuerId\" = {retiredId}",
            cancellationToken
        );
        if (figuresFollow)
            policy = RuleFigures(policy.Rules, follow: true);
        var rekeyer = EquityReferenceRekeyer.Create(_context.Database, catalog, policy, report);
        // A moved alias may meet a candidate even if the retired issuer had no watch of its own.
        // Capture the numbers now, but advance only the row that survives all the folds.
        var moved = await _context
            .Set<LateCusipSeries>()
            .Where(row => row.EquityIssuerId == retiredId)
            .Select(row => row.Cusip)
            .Union(
                _context
                    .Set<EquityIssuerCusipAlias>()
                    .Where(row =>
                        row.EquityIssuerId == retiredId
                        && row.ProofKind != null
                        && row.ProofKind != CusipHandoverProof.SameNumber
                    )
                    .Select(row => row.Cusip.ToUpper())
            )
            .ToListAsync(cancellationToken);
        // Trigger-guarded rows are lifted out before the securities move, then re-inserted under the survivor.
        var references = rekeyer
            .IssuerReferences(IssuerTable, IssuerKey, IssuerColumnSuffix)
            .OrderBy(reference => policy.Rule(reference.Table)?.Reinsert == true ? 0 : 1)
            .ToList();
        foreach (var reference in references)
            await rekeyer.Rekey(reference, retiredId, survivorId, cancellationToken);
        await rekeyer.ReplaceInList(
            new EquityColumnReference("HoldingsCusipRescan", "AffectedIssuerIds"),
            retiredId,
            survivorId,
            cancellationToken
        );
        if (!report.IsClean)
            return;
        await rekeyer.Reattach(survivorId, cancellationToken);
        // Only once the issuer-level staging is re-inserted: the listing fold stages rows of its own.
        var promotions = new List<(string Cusip, bool Changed)>();
        if (request.SuccessorFold)
        {
            await FoldListings(retired, survivor, report, promotions, cancellationToken);
            if (!report.IsClean)
                return;
        }

        await EquityIdentityManager.AdvanceMergedLateSeries(
            _context,
            _issuers,
            survivorId,
            moved,
            promotions,
            cancellationToken
        );

        // The audit row commits only with the merge, so it records the merge as executed.
        report.Executed = request.Execute;
        _context.Add(
            new EquityIssuerMerge
            {
                RetiredIssuerId = retiredId,
                SurvivingIssuerId = survivorId,
                EvidenceKind = request.EvidenceKind,
                EvidenceSourceRecordIds = request.EvidenceSourceRecordIds.Distinct().ToList(),
                RetiredIssuerJson = JsonSerializer.Serialize(Snapshot(retired)),
                ReportJson = JsonSerializer.Serialize(report),
                MergedBy = request.MergedBy,
                MergedAt = DateTime.UtcNow,
            }
        );
        await _context.SaveChangesAsync(cancellationToken);
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM \"EquityIssuer\" WHERE \"Id\" = {retiredId}",
            cancellationToken
        );
        await Enrich(survivor, retired, request.SuccessorFold, cancellationToken);
        // Beside the survivor's own figures its calendar stays: Validate refused two that differ.
        if (
            !request.SuccessorFold
            && (request.SurvivorFiguresGovernThrough == null || survivor.FiscalYearEndMonth == null)
            && figures.AnyMoved(report)
        )
        {
            await AdoptFiscalCalendar(survivor, retired, cancellationToken);
            await AdoptFiscalYearNaming(survivor, retired, cancellationToken);
        }
        if (request.SuccessorFold)
            await AdoptRegistrant(survivor, retired, cancellationToken);
    }

    private async Task AskGuards(
        EquityIssuerMergeRequest request,
        EquityIssuerMergeReport report,
        CancellationToken cancellationToken
    )
    {
        foreach (var guard in _mergeGuards)
        {
            try
            {
                report.Refusals.AddRange(
                    await guard.Refusals(
                        _context,
                        request,
                        report.WithdrawnFacts,
                        cancellationToken
                    )
                );
            }
            finally
            {
                // The merge saves its audit row through this context, and must save nothing a guard tracked.
                _context.ChangeTracker.Clear();
            }
        }
    }

    private async Task RunWriters(
        EquityIssuerMergeRequest request,
        IReadOnlyList<EquityWithdrawnAccession> withdrawn,
        CancellationToken cancellationToken
    )
    {
        foreach (var writer in _mergeWriters)
        {
            try
            {
                await writer.Write(_context, request, withdrawn, cancellationToken);
            }
            finally
            {
                // As after a guard: the audit row's save must not carry what a writer left unsaved.
                _context.ChangeTracker.Clear();
            }
        }
    }

    // Asked while MergeCore holds both issuer locks, so a writer that takes its issuer's lock cannot change what a guard reads.
    private async Task HoldFolds(
        List<(EquityListing From, EquityListing To)> folds,
        EquityIssuerMergeReport report,
        CancellationToken cancellationToken
    )
    {
        var listingFolds = folds
            .Select(fold => new EquityListingFold(fold.From.Id, fold.To.Id, fold.To.Ticker))
            .ToList();
        foreach (var guard in _foldGuards)
        {
            var holds = await guard.Holds(listingFolds, cancellationToken);
            report.Refusals.AddRange(holds);
            report.Held |= holds.Count > 0;
        }
    }

    // The retired issuer's U.S. listings now belong to the survivor; each one that repeats a survivor
    // listing's ticker folds into that listing, so the ticker keeps one series and one id. The survivor
    // listing takes the live directory designation and the retired listing's current identity (venue,
    // verification), and a retired security emptied by the folds passes its identity (ISIN, CUSIP,
    // registration, source identifiers) to the security that absorbed its listings, the predecessor's
    // CUSIP staying resolvable as an alias. Second lines decide nothing here: they follow their security
    // with their own rows and prices.
    private async Task FoldListings(
        EquityIssuer retired,
        EquityIssuer survivor,
        EquityIssuerMergeReport report,
        List<(string Cusip, bool Changed)> promotions,
        CancellationToken cancellationToken
    )
    {
        var survivorListings = survivor
            .Securities.SelectMany(security => security.Listings)
            .Where(listing => listing.MarketCountryCode == "US")
            .ToList();
        var folds = new List<(EquityListing From, EquityListing To)>();
        foreach (
            var from in retired
                .Securities.SelectMany(security => security.Listings)
                .Where(listing => listing.MarketCountryCode == "US")
        )
        {
            var matches = survivorListings.Where(listing => listing.Ticker == from.Ticker).ToList();
            if (matches.Count > 1)
            {
                report.Refusals.Add(
                    $"Listing {from.Ticker} matches {matches.Count} survivor listings."
                );
                return;
            }
            if (matches.Count == 0)
                continue;
            var to = matches[0];
            // A listing's denomination is fixed once it records a dividend, so two never blend.
            if (
                from.TradingCurrency != null
                && to.TradingCurrency != null
                && from.TradingCurrency != to.TradingCurrency
            )
            {
                report.Refusals.Add(
                    $"Listing {from.Ticker} trades in {to.TradingCurrency} on the survivor and {from.TradingCurrency} on the retired issuer."
                );
                return;
            }
            // Two retired listings of one ticker would each hand the survivor a different venue identity.
            if (folds.Any(fold => fold.To.Id == to.Id))
            {
                report.Refusals.Add($"Listing {from.Ticker} is held twice by the retired issuer.");
                return;
            }
            folds.Add((from, to));
        }
        var absorbed = new List<(EquitySecurity From, EquitySecurity To)>();
        foreach (
            var security in retired.Securities.Where(security =>
                security.Listings.Any(listing => !listing.IsSecondLine)
                && security
                    .Listings.Where(listing => !listing.IsSecondLine)
                    .All(listing => folds.Any(fold => fold.From.Id == listing.Id))
            )
        )
        {
            var targets = folds
                .Where(fold => fold.From.EquitySecurityId == security.Id)
                .Select(fold => fold.To.EquitySecurityId)
                .Distinct()
                .ToList();
            if (targets.Count != 1)
            {
                report.Refusals.Add(
                    $"Security {security.Id} folds into {targets.Count} survivor securities."
                );
                return;
            }
            absorbed.Add((security, survivor.Securities.Single(row => row.Id == targets[0])));
        }
        if (folds.Count > 0)
        {
            await HoldFolds(folds, report, cancellationToken);
            if (!report.IsClean)
                return;
        }

        var policy = ListingPolicy();
        var rekeyer = await EquityReferenceRekeyer.Create(
            _context.Database,
            policy,
            report,
            cancellationToken
        );
        var references = rekeyer
            .IssuerReferences(ListingTable, ListingKey, ListingColumnSuffix)
            .OrderBy(reference => policy.Rule(reference.Table)?.Reinsert == true ? 0 : 1)
            .ToList();
        foreach (var (from, to) in folds)
        {
            // Re-inserted dividends must match the listing's denomination, so a survivor listing
            // without one takes the retired listing's first; one that records dividends has one.
            if (to.TradingCurrency == null && from.TradingCurrency != null)
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE \"EquityListing\" SET \"TradingCurrency\" = {from.TradingCurrency} WHERE \"Id\" = {to.Id}",
                    cancellationToken
                );
            // Dates either listing's start kept from it are owed by the one that stays; its duplicate is
            // dropped below. LEAST and GREATEST pass over a null.
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "EquityListingFundSymbolStart" AS kept SET
                    "WithdrawnFrom" = LEAST(kept."WithdrawnFrom", dropped."WithdrawnFrom"),
                    "OwedBefore" = GREATEST(kept."OwedBefore", dropped."OwedBefore")
                FROM "EquityListingFundSymbolStart" AS dropped
                WHERE kept."EquityListingId" = {to.Id} AND dropped."EquityListingId" = {from.Id}
                  AND dropped."Ticker" = kept."Ticker"
                """,
                cancellationToken
            );
            // The same for a company's start. The survivor also takes the dropped listing's fails, so the
            // archive is read again for every proven number.
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "EquityListingCompanySymbolStart" AS kept SET
                    "FailsReadCusips" = ARRAY[]::text[],
                    "WithdrawnFrom" = LEAST(kept."WithdrawnFrom", dropped."WithdrawnFrom"),
                    "FailsSkippedFrom" = LEAST(kept."FailsSkippedFrom", dropped."FailsSkippedFrom"),
                    "OwedBefore" = GREATEST(kept."OwedBefore", dropped."OwedBefore")
                FROM "EquityListingCompanySymbolStart" AS dropped
                WHERE kept."EquityListingId" = {to.Id} AND dropped."EquityListingId" = {from.Id}
                  AND dropped."Ticker" = kept."Ticker"
                """,
                cancellationToken
            );
            // Union owed FINRA coverage ranges onto the surviving listing before duplicate rows drop.
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "FinraListingCoverage" AS kept SET
                    "OwedFrom" = LEAST(kept."OwedFrom", dropped."OwedFrom"),
                    "OwedThrough" = GREATEST(kept."OwedThrough", dropped."OwedThrough"),
                    "OwedSince" = LEAST(kept."OwedSince", dropped."OwedSince"),
                    "AbsentSince" = CASE
                        WHEN kept."AbsentSince" IS NULL OR dropped."AbsentSince" IS NULL THEN NULL
                        ELSE LEAST(kept."AbsentSince", dropped."AbsentSince")
                    END,
                    "LastConflictDate" = GREATEST(kept."LastConflictDate", dropped."LastConflictDate"),
                    "UpdatedAt" = GREATEST(kept."UpdatedAt", dropped."UpdatedAt")
                FROM "FinraListingCoverage" AS dropped
                WHERE kept."EquityListingId" = {to.Id} AND dropped."EquityListingId" = {from.Id}
                  AND dropped."Dataset" = kept."Dataset"
                  AND dropped."SourceTicker" = kept."SourceTicker"
                """,
                cancellationToken
            );
            foreach (var reference in references)
            {
                await rekeyer.Rekey(reference, from.Id, to.Id, cancellationToken);
                await rekeyer.ResetSurvivor(reference, to.Id, cancellationToken);
            }
            if (!report.IsClean)
                return;
            await rekeyer.Reattach(to.Id, cancellationToken);
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM \"EquityListing\" WHERE \"Id\" = {from.Id}",
                cancellationToken
            );
            // The live designation and venue identity pass to the survivor listing, once the retired
            // listing no longer holds the active (venue, ticker) slot; its series changed, so its
            // completion is verified again. A lifecycle whose later listing date follows the earlier
            // delisting was relisted, so the delisting no longer stands.
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "EquityListing" SET
                    "Active" = "Active" OR {from.Active},
                    "IsDirectoryListed" = "IsDirectoryListed" OR {from.IsDirectoryListed},
                    "IsReferenceListed" = "IsReferenceListed" OR {from.IsReferenceListed},
                    "WasReferenceListed" = "WasReferenceListed" OR {from.WasReferenceListed},
                    "ListedOn" = CASE WHEN "ListedOn" IS NULL THEN NULL ELSE LEAST("ListedOn", {from.ListedOn}) END,
                    "DelistedOn" = CASE
                        WHEN "Active" OR {from.Active} THEN NULL
                        WHEN "ListedOn" IS NOT NULL AND GREATEST("DelistedOn", {from.DelistedOn}) < LEAST("ListedOn", {from.ListedOn}) THEN NULL
                        ELSE GREATEST("DelistedOn", {from.DelistedOn}) END,
                    "MarketIdentifierCode" = coalesce({from.MarketIdentifierCode}, "MarketIdentifierCode"),
                    "QuoteUnitMultiplier" = coalesce({from.QuoteUnitMultiplier}, "QuoteUnitMultiplier"),
                    "IdentityState" = GREATEST("IdentityState", {(int)from.IdentityState}),
                    "IdentitySourceUrl" = coalesce({from.IdentitySourceUrl}, "IdentitySourceUrl"),
                    "PriceHistoryBackfilled" = FALSE,
                    "HistoricalPriceBackfillAttemptedAt" = NULL
                WHERE "Id" = {to.Id}
                """,
                cancellationToken
            );
            report.Change(ListingTable, ListingKey).DroppedDuplicates++;
            report.Remaps.Add(new EquityKeyRemap(ListingTable, from.Id, to.Id));
        }
        foreach (var (from, to) in absorbed)
        {
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"EquitySecuritySourceIdentifier\" SET \"EquitySecurityId\" = {to.Id} WHERE \"EquitySecurityId\" = {from.Id}",
                cancellationToken
            );
            // The retired security's aliases follow it, or the delete would clear which share they named.
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"EquityIssuerCusipAlias\" SET \"EquitySecurityId\" = {to.Id} WHERE \"EquitySecurityId\" = {from.Id}",
                cancellationToken
            );
            var secondLines = from
                .Listings.Where(listing => listing.IsSecondLine)
                .Select(listing => listing.Id)
                .ToList();
            if (secondLines.Count > 0)
                await new EquityListingRepository(_context).MoveToSecurity(
                    secondLines,
                    to.Id,
                    cancellationToken
                );
            // Deleted first, so the unique ISIN is free for the security that continues.
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM \"EquitySecurity\" WHERE \"Id\" = {from.Id}",
                cancellationToken
            );
            if (from.Cusip != null && to.Cusip != null && from.Cusip != to.Cusip)
            {
                // Filings cite the retired CUSIP for quarters after a change, so it stays resolvable.
                var settled = (
                    await _issuers.GetCusipSettlementDates([to.Cusip], cancellationToken)
                ).GetValueOrDefault(to.Cusip);
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO "EquityIssuerCusipAlias"
                        ("Id", "EquityIssuerId", "Cusip", "CreationTime", "EquitySecurityId", "FirstSettledOn", "LastSettledOn")
                    VALUES ({Guid.NewGuid()}, {survivor.Id}, {to.Cusip}, {DateTime.UtcNow}, {to.Id},
                        {settled?.FirstSettledOn}, {settled?.LastSettledOn})
                    ON CONFLICT ("Cusip") DO NOTHING
                    """,
                    cancellationToken
                );
            }
            if (from.Cusip != null)
            {
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"DELETE FROM \"EquityIssuerCusipAlias\" WHERE \"EquityIssuerId\" = {survivor.Id} AND \"Cusip\" = {from.Cusip}",
                    cancellationToken
                );
                promotions.Add((from.Cusip.ToUpperInvariant(), from.Cusip != to.Cusip));
            }
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "EquitySecurity" SET
                    "Isin" = coalesce({from.Isin}, "Isin"),
                    "Cusip" = coalesce({from.Cusip}, "Cusip"),
                    "SharesOutstanding" = CASE WHEN {from.SharesOutstanding} > 0 THEN {from.SharesOutstanding} ELSE "SharesOutstanding" END,
                    "MarketCapitalization" = CASE WHEN {from.MarketCapitalization} > 0 THEN {from.MarketCapitalization} ELSE "MarketCapitalization" END,
                    "RegistrationType" = CASE WHEN {(int)from.RegistrationType} <> 0 THEN {(int)
                    from.RegistrationType} ELSE "RegistrationType" END,
                    "RegistrationTitle" = coalesce({from.RegistrationTitle}, "RegistrationTitle"),
                    "SecurityType" = CASE WHEN {(int)from.SecurityType} <> 0 THEN {(int)
                    from.SecurityType} ELSE "SecurityType" END,
                    "IdentitySourceUrl" = coalesce({from.IdentitySourceUrl}, "IdentitySourceUrl")
                WHERE "Id" = {to.Id}
                """,
                cancellationToken
            );
        }
        // Any other retired security left without listings goes with its issuer.
        foreach (var security in retired.Securities)
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                DELETE FROM "EquitySecurity" WHERE "Id" = {security.Id}
                    AND NOT EXISTS (SELECT 1 FROM "EquityListing" WHERE "EquitySecurityId" = {security.Id})
                """,
                cancellationToken
            );
    }

    // The survivor continues as the successor registrant: its CIK, and its filings from here on, are the
    // retired issuer's, while its own CIK stays attached so the predecessor's filings keep flowing in.
    // The registrant profile is read again under the new CIK.
    private async Task AdoptRegistrant(
        EquityIssuer survivor,
        EquityIssuer retired,
        CancellationToken cancellationToken
    )
    {
        var secondaryCiks = survivor
            .SecondaryCiks.Concat(retired.SecondaryCiks)
            .Append(survivor.Cik)
            .Where(cik => cik != null && cik != retired.Cik)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "EquityIssuer" SET
                "Cik" = {retired.Cik},
                "SecondaryCiks" = {secondaryCiks},
                "EntityType" = coalesce({retired.EntityType}, "EntityType"),
                "Sic" = coalesce({retired.Sic}, "Sic"),
                "SecRegistrantProfileReadOn" = NULL,
                "BdcHistoryReadOn" = NULL,
                "PeriodicReportFileNumber" = NULL
            WHERE "Id" = {survivor.Id}
            """,
            cancellationToken
        );
    }

    private async Task Validate(
        EquityIssuerMergeRequest request,
        EquityIssuer retired,
        EquityIssuer survivor,
        EquityIssuerMergeReport report,
        CancellationToken cancellationToken
    )
    {
        var refusals = report.Refusals;
        if (request.RetiredIssuerId == request.SurvivingIssuerId)
            refusals.Add("An issuer cannot be merged into itself.");
        if (retired == null || survivor == null)
        {
            refusals.Add("Both issuers must exist.");
            return;
        }
        if (
            string.IsNullOrWhiteSpace(request.EvidenceKind)
            || string.IsNullOrWhiteSpace(request.MergedBy)
        )
            refusals.Add("A merge records its evidence kind and operator.");
        if (request.WithdrawnFactForms.Any(string.IsNullOrWhiteSpace))
            refusals.Add("A withdrawn fact form must name a report form.");
        if (request.WithdrawnFactPrefixes.Any(string.IsNullOrWhiteSpace))
            refusals.Add(
                "A withdrawn fact prefix must name a source; a blank one matches every fact."
            );
        if (request.SurvivorFiguresGovernThrough != null)
        {
            if (request.SuccessorFold)
                refusals.Add("A successor fold moves every figure; it takes no governed range.");
            // The figures that follow carry the retired issuer's fiscal labels beside the survivor's own.
            if (
                retired.FiscalYearEndMonth != null
                && survivor.FiscalYearEndMonth != null
                && (retired.FiscalYearEndMonth, retired.FiscalYearEndDay)
                    != (survivor.FiscalYearEndMonth, survivor.FiscalYearEndDay)
            )
                refusals.Add("The two issuers record different fiscal year ends.");
        }
        if (request.SuccessorFold)
        {
            if (retired.Cik == null || survivor.Cik == null)
                refusals.Add("A successor fold joins two SEC filers.");
            var listedTicker = UsEquityDirectory.MainLine(retired)
                is { MarketCountryCode: "US" } listed
                ? listed.Ticker
                : null;
            if (
                listedTicker == null
                || !survivor
                    .Securities.SelectMany(security => security.Listings)
                    .Any(listing =>
                        listing.MarketCountryCode == "US" && listing.Ticker == listedTicker
                    )
            )
                refusals.Add(
                    "A successor fold needs the retired issuer's listed ticker on the survivor."
                );
        }
        else if (retired.Cik != null || retired.SecondaryCiks.Count > 0)
            refusals.Add("An SEC filer is never the retired issuer.");
        if (
            retired.LegalEntityIdentifier != null
            && survivor.LegalEntityIdentifier != null
            && retired.LegalEntityIdentifier != survivor.LegalEntityIdentifier
        )
            refusals.Add("The issuers carry different legal entity identifiers.");
        var survivorIsins = survivor
            .Securities.Where(security => security.Isin != null)
            .Select(security => security.Isin)
            .ToHashSet(StringComparer.Ordinal);
        if (
            retired.Securities.Any(security =>
                security.Isin != null && survivorIsins.Contains(security.Isin)
            )
        )
            refusals.Add(
                "Both issuers hold a security with the same ISIN; merge the security first."
            );

        var evidence = request.EvidenceSourceRecordIds.Distinct().ToList();
        var found =
            evidence.Count == 0
                ? 0
                : await _context
                    .Set<EquityDirectorySourceRecord>()
                    .CountAsync(record => evidence.Contains(record.Id), cancellationToken);
        if (evidence.Count == 0 || found != evidence.Count)
            refusals.Add("Every merge cites stored source evidence.");
    }

    // Figures that followed the merge were labelled against the retired issuer's fiscal year end, so that calendar
    // follows them, with where it came from: a year end read from the annual reports leaves quarters and held
    // comparatives at their filings' labels. The survivor's own came from a registration that supplied no figures.
    private async Task AdoptFiscalCalendar(
        EquityIssuer survivor,
        EquityIssuer retired,
        CancellationToken token
    )
    {
        if (retired.FiscalYearEndMonth == null)
            return;
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "EquityIssuer" SET
                "FiscalYearEndMonth" = {retired.FiscalYearEndMonth},
                "FiscalYearEndDay" = {retired.FiscalYearEndDay},
                "FiscalYearEndMonthChangedAt" = {retired.FiscalYearEndMonthChangedAt},
                "FiscalYearEndMonthBeforeChange" = {retired.FiscalYearEndMonthBeforeChange}
            WHERE "Id" = {survivor.Id}
            """,
            token
        );
    }

    // How the company names those figures' fiscal years follows them too, always whole: a value beside the other
    // issuer's source would be credited to evidence that never settled it. A naming the company's own disclosures
    // settled for the survivor owes nothing to figures and stays.
    private async Task AdoptFiscalYearNaming(
        EquityIssuer survivor,
        EquityIssuer retired,
        CancellationToken token
    )
    {
        if (survivor.FiscalYearLabelOffsetSource == FiscalYearNamingSource.CompanyDisclosures)
            return;
        if (
            retired.FiscalYearLabelOffset == null
            && retired.FiscalYearLabelOffsetSource == null
            && retired.FilingFiscalYearLabelOffset == null
            && retired.FilingMajorityFiscalYearLabelOffset == null
        )
            return;
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "EquityIssuer" SET
                "FiscalYearLabelOffset" = {retired.FiscalYearLabelOffset},
                "FiscalYearLabelOffsetSource" = {(int?)retired.FiscalYearLabelOffsetSource},
                "FilingFiscalYearLabelOffset" = {retired.FilingFiscalYearLabelOffset},
                "FilingMajorityFiscalYearLabelOffset" = {retired.FilingMajorityFiscalYearLabelOffset}
            WHERE "Id" = {survivor.Id}
            """,
            token
        );
    }

    // Names stay searchable, and only empty survivor fields are filled; a fiscal calendar transfers only with
    // the figures it labelled.
    // A successor fold takes the retired issuer's name, the registrant's current one, and keeps the old
    // name as an alias.
    private async Task Enrich(
        EquityIssuer survivor,
        EquityIssuer retired,
        bool successorFold,
        CancellationToken token
    )
    {
        var name =
            successorFold && !string.IsNullOrWhiteSpace(retired.Name)
                ? retired.Name
                : survivor.Name;
        var aliases = survivor.NameAliases.ToList();
        foreach (var candidate in retired.NameAliases.Prepend(retired.Name).Prepend(survivor.Name))
        {
            if (
                !string.IsNullOrWhiteSpace(candidate)
                && !string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)
                && !aliases.Contains(candidate, StringComparer.OrdinalIgnoreCase)
            )
                aliases.Add(candidate);
        }
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "EquityIssuer" SET
                "Name" = {name},
                "NameAliases" = {aliases},
                "LegalEntityIdentifier" = coalesce("LegalEntityIdentifier", {retired.LegalEntityIdentifier}),
                "Website" = coalesce("Website", {retired.Website}),
                "Description" = coalesce("Description", {retired.Description}),
                "IndustryId" = coalesce("IndustryId", {retired.IndustryId})
            WHERE "Id" = {survivor.Id}
            """,
            token
        );
    }

    private static object Snapshot(EquityIssuer issuer) =>
        new
        {
            issuer.Id,
            issuer.Name,
            issuer.NameAliases,
            issuer.Cik,
            issuer.SecondaryCiks,
            issuer.LegalEntityIdentifier,
            issuer.Website,
            issuer.Description,
            issuer.IdentitySourceUrl,
            issuer.IndustryId,
            issuer.FiscalYearEndMonth,
            issuer.FiscalYearEndDay,
            issuer.FiscalYearLabelOffset,
            issuer.FiscalYearLabelOffsetSource,
            issuer.FilingFiscalYearLabelOffset,
            issuer.FilingMajorityFiscalYearLabelOffset,
            Securities = issuer.Securities.Select(security => new
            {
                security.Id,
                security.Isin,
                security.Cusip,
                Listings = security.Listings.Select(listing => new
                {
                    listing.Id,
                    listing.Ticker,
                    listing.MarketIdentifierCode,
                }),
            }),
        };
}
