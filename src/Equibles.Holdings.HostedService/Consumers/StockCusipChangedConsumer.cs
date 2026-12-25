using System.Data;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Repositories;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Messaging.Attributes;
using Equibles.Messaging.Contracts.CommonStocks;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Consumers;

/// <summary>Retains the source identities to discover missing positions without resetting the bulk ledger.</summary>
[Consumer]
public class StockCusipChangedConsumer(
    HoldingsCusipRescanRepository requests,
    HoldingsReplayBatchRepository batches,
    EquityIssuerRepository issuers,
    HoldingsRescanSignal signal,
    ILogger<StockCusipChangedConsumer> logger
) : IConsumer<StockCusipChanged>
{
    public async Task Consume(ConsumeContext<StockCusipChanged> context)
    {
        var message = context.Message;
        var changed = (message.ChangedCusips ?? [])
            .Where(cusip => !string.IsNullOrWhiteSpace(cusip))
            .Select(cusip => cusip.Trim().ToUpperInvariant())
            .Distinct()
            .ToList();
        if (
            string.IsNullOrWhiteSpace(message.Cusip)
            && string.IsNullOrWhiteSpace(message.PreviousCusip)
            && changed.Count == 0
        )
            return;
        var request = new HoldingsCusipRescan
        {
            Id = context.MessageId ?? Guid.NewGuid(),
            EquityIssuerId = message.CommonStockId,
            Ticker = message.Ticker,
            PreviousCusip = message.PreviousCusip,
            Cusip = message.Cusip,
            ChangedCusips = changed,
        };
        await using (
            var transaction = await requests.CreateTransaction(
                IsolationLevel.ReadCommitted,
                context.CancellationToken
            )
        )
        {
            var batch = await batches.LockOpen(DateTime.UtcNow, context.CancellationToken);
            var owners = await HoldingsCusipRescanService.LoadOwners(
                issuers,
                [request],
                context.CancellationToken
            );
            if (
                batch != null
                && !await LeaveOutHeld(request, batch, owners, context.CancellationToken)
            )
            {
                logger.LogInformation(
                    "The open replay batch already holds the 13F rescan of {Ticker}",
                    message.Ticker
                );
                return;
            }
            // Kept with the request, since a CUSIP can have another owner by the time it is scanned.
            request.AffectedIssuerIds = HoldingsCusipRescanService.AffectedIssuers(request, owners);
            await requests.Enqueue(request, context.CancellationToken);
            await transaction.CommitAsync(context.CancellationToken);
        }
        signal.RequestRescan();
        logger.LogInformation(
            "Queued source-based 13F rescan for {Ticker}: {PreviousCusip} -> {Cusip}",
            message.Ticker,
            message.PreviousCusip,
            message.Cusip
        );
    }

    // A batch finished after a restart announces its conversions again. Only a request the batch
    // holds stands in for the new one: no archive was read for it yet, while any other open request
    // may be half scanned under the identities before this change. Returns whether anything is left.
    private async Task<bool> LeaveOutHeld(
        HoldingsCusipRescan request,
        HoldingsReplayBatch batch,
        IReadOnlyDictionary<string, CusipTarget> owners,
        CancellationToken cancellationToken
    )
    {
        var held = await requests
            .GetAll()
            .AsNoTracking()
            .Where(row =>
                row.EquityIssuerId == request.EquityIssuerId
                && row.RequestedAt >= batch.StartedAt
                && row.CompletedAt == null
                && row.ScannedThrough == null
            )
            .ToListAsync(cancellationToken);
        if (request.ChangedCusips.Count == 0)
            return !held.Any(row =>
                row.ChangedCusips is not { Count: > 0 }
                && Numbers(request).All(cusip => Covers(row, cusip, owners))
            );
        request.ChangedCusips = request
            .ChangedCusips.Where(cusip => !held.Any(row => Covers(row, cusip, owners)))
            .ToList();
        return request.ChangedCusips.Count != 0;
    }

    // Held for the number, and naming the issuer that owns it now, whose pages say so meanwhile.
    private static bool Covers(
        HoldingsCusipRescan held,
        string cusip,
        IReadOnlyDictionary<string, CusipTarget> owners
    ) =>
        Numbers(held).Contains(cusip, StringComparer.OrdinalIgnoreCase)
        && (
            !owners.TryGetValue(cusip, out var owner)
            || held.AffectedIssuerIds?.Contains(owner.CommonStockId) == true
        );

    // The numbers a scan of the request looks for by name.
    private static IEnumerable<string> Numbers(HoldingsCusipRescan row) =>
        (row.ChangedCusips is { Count: > 0 } changed ? changed : [row.PreviousCusip, row.Cusip])
            .Where(cusip => !string.IsNullOrWhiteSpace(cusip))
            .Select(cusip => cusip.Trim());
}
