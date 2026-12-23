using Equibles.CommonStocks.Repositories;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Messaging.Attributes;
using Equibles.Messaging.Contracts.CommonStocks;
using MassTransit;

namespace Equibles.Holdings.HostedService.Consumers;

/// <summary>Retains the source identities to discover missing positions without resetting the bulk ledger.</summary>
[Consumer]
public class StockCusipChangedConsumer(
    HoldingsCusipRescanRepository requests,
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
        // Kept with the request, since a CUSIP can have another owner by the time it is scanned.
        request.AffectedIssuerIds = HoldingsCusipRescanService.AffectedIssuers(
            request,
            await HoldingsCusipRescanService.LoadOwners(
                issuers,
                [request],
                context.CancellationToken
            )
        );
        await requests.Enqueue(request, context.CancellationToken);
        signal.RequestRescan();
        logger.LogInformation(
            "Queued source-based 13F rescan for {Ticker}: {PreviousCusip} -> {Cusip}",
            message.Ticker,
            message.PreviousCusip,
            message.Cusip
        );
    }
}
