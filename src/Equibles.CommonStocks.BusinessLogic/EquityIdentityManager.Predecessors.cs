using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Messaging.Contracts.CommonStocks;
using Microsoft.EntityFrameworkCore.Storage;

namespace Equibles.CommonStocks.BusinessLogic;

public partial class EquityIdentityManager
{
    /// <summary>
    /// Gives an issuer's proven earlier numbers to its main share: each stops naming a former symbol or
    /// a retired security and becomes a retired CUSIP of the main one, or the main share's own number
    /// when that share kept it through the change of symbol and has none stored.
    /// </summary>
    /// <remarks>
    /// All of the issuer's numbers move in one transaction or none does. A number that is a claim and
    /// an alias at once resolves nowhere, so the claim goes and the alias comes in the same commit.
    /// </remarks>
    /// <param name="judge">
    /// Judges the numbers again and returns them last hop first, or null when a proof no longer holds.
    /// It runs under the CUSIP identity lock and the issuer's, so what it reads cannot change before
    /// the commit.
    /// </param>
    public async Task<PredecessorConversionResult> ConvertProvenPredecessors(
        Guid issuerId,
        int ruleVersion,
        Func<CancellationToken, Task<IReadOnlyList<ProvenPredecessor>>> judge,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(judge);
        await using var transaction = await _commonStockRepository.BeginCusipIdentityWrite(
            cancellationToken
        );
        var issuer = await _commonStockRepository.GetForUpdate(issuerId, cancellationToken);
        var main = UsEquityDirectory.MainLine(issuer)?.Security;
        if (main == null)
            return PredecessorConversionResult.Gone;
        var predecessors = await judge(cancellationToken);
        if (predecessors == null)
            return PredecessorConversionResult.NotProven;

        foreach (var predecessor in predecessors)
        {
            var refusal = await StagePredecessor(issuer, main, predecessor, ruleVersion);
            if (refusal != null)
                return refusal.Value;
        }

        await SaveAndAnnounce(issuer, transaction, cancellationToken);
        return PredecessorConversionResult.Converted;
    }

    /// <summary>
    /// Turns a retired CUSIP of the main share that names another class into that class's own listed
    /// claim. Returns whether it did.
    /// </summary>
    /// <param name="judge">
    /// Judges the alias again under the locks and returns the claim it should be, or null.
    /// </param>
    public async Task<bool> MoveRetiredCusipToListing(
        Guid issuerId,
        string cusip,
        Func<CancellationToken, Task<EquityListingCusipEvidence>> judge,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(judge);
        await using var transaction = await _commonStockRepository.BeginCusipIdentityWrite(
            cancellationToken
        );
        var issuer = await _commonStockRepository.GetForUpdate(issuerId, cancellationToken);
        if (UsEquityDirectory.MainLine(issuer) == null)
            return false;
        var held = await GetCusipClaims(cusip);
        if (
            held.Aliases is not [var alias]
            || alias.EquityIssuerId != issuerId
            || held.PrimaryOwnerIds.Count > 0
            || held.Listings.Count > 0
            || await judge(cancellationToken) is not { } claim
        )
            return false;

        await RemoveCusipAlias(alias);
        _commonStockRepository.AddListedCusip(claim);
        await SaveAndAnnounce(issuer, transaction, cancellationToken);
        return true;
    }

    // Null when staged. Nothing is saved here, so a refusal leaves the caller's transaction to roll back.
    private async Task<PredecessorConversionResult?> StagePredecessor(
        EquityIssuer issuer,
        EquitySecurity main,
        ProvenPredecessor predecessor,
        int ruleVersion
    )
    {
        var cusip = predecessor.Cusip.ToUpperInvariant();
        var held = await GetCusipClaims(cusip);
        if (
            held.PrimaryOwnerIds.Any(owner => owner != issuer.Id)
            || held.Aliases.Any(alias => alias.EquityIssuerId != issuer.Id)
            || held.Listings.Any(claim => claim.EquityIssuerId != issuer.Id)
        )
            return PredecessorConversionResult.HeldElsewhere;
        // A number can be moved to its fund's issuer after the verdict. The line it was judged by then
        // runs through another issuer, whatever the symbols still say.
        foreach (var later in new[] { predecessor.NextCusip, main.Cusip }.OfType<string>())
        {
            var next = await GetCusipClaims(later.ToUpperInvariant());
            if (
                next.PrimaryOwnerIds.Any(owner => owner != issuer.Id)
                || next.Aliases.Any(alias => alias.EquityIssuerId != issuer.Id)
                || next.Listings.Any(claim => claim.EquityIssuerId != issuer.Id)
            )
                return PredecessorConversionResult.HeldElsewhere;
        }

        var retired = issuer
            .Securities.Where(security =>
                security.Id != main.Id
                && string.Equals(security.Cusip, cusip, StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
        if (held.Listings.Count == 0 && retired.Count == 0)
            return PredecessorConversionResult.Gone;
        // A listing that still trades would be left without a number; a second line is an unrequested
        // quote of the retired security, and clearing the number is what withdraws it.
        if (
            retired
                .SelectMany(security => security.Listings)
                .Any(listing => listing.Active && !listing.IsSecondLine)
        )
            return PredecessorConversionResult.StillTrading;

        foreach (var claim in held.Listings)
            _commonStockRepository.DeleteListedCusip(claim);
        foreach (var security in retired)
        {
            security.Cusip = null;
            if (Embeds(security.Isin, cusip))
                security.Isin = null;
        }

        if (predecessor.Proof == CusipHandoverProof.SameNumber && main.Cusip == null)
            main.Cusip = cusip;
        if (string.Equals(main.Cusip, cusip, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var alias in held.Aliases)
                _commonStockRepository.DeleteCusipAlias(alias);
            // An open candidate can become the main number without ever having been an alias.
            await EndLateSeries(issuer.Id, cusip);
            return null;
        }

        var kept =
            held.Aliases.FirstOrDefault()
            ?? _commonStockRepository.AddCusipAlias(
                new EquityIssuerCusipAlias { EquityIssuerId = issuer.Id, Cusip = cusip }
            );
        var previousLast = kept.LastSettledOn;
        kept.EquitySecurityId = main.Id;
        kept.FirstSettledOn = predecessor.FirstSettledOn;
        kept.LastSettledOn = predecessor.LastSettledOn;
        kept.ProofKind = predecessor.Proof;
        kept.ProofSource = predecessor.ProofSource;
        kept.RuleVersion = ruleVersion;
        await StageLateSeries(kept, previousLast, main.Cusip, predecessor);
        return null;
    }

    // ISO 6166 numbers the ISIN of a North American or CINS-numbered share after its CUSIP.
    private static bool Embeds(string isin, string cusip) =>
        isin is { Length: 12 }
        && string.Equals(isin.Substring(2, 9), cusip, StringComparison.OrdinalIgnoreCase);

    // The event follows the commit: one lost in between delays the rescans of the filings that cite the
    // numbers, and the label convergence finds the change by itself.
    private async Task SaveAndAnnounce(
        EquityIssuer issuer,
        IDbContextTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        var resolvedBefore = await ResolveCusips(issuer.Id);
        await _commonStockRepository.SaveChanges();
        var changedCusips = await ChangedCusips(issuer.Id, resolvedBefore);
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);

        var mainLine = UsEquityDirectory.MainLine(issuer);
        await _bus.Publish(
            new StockCusipChanged(
                issuer.Id,
                mainLine.Ticker,
                null,
                mainLine.Security.Cusip,
                changedCusips
            ),
            cancellationToken
        );
    }
}
