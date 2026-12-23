using Equibles.CommonStocks.Repositories;
using Equibles.Integrations.Lse;

namespace Equibles.EquityMarkets.HostedService.Services;

// London's exchange-traded funds, from the instrument list's ETF sheet.
public class LseExchangeTradedProductSource(
    LseInstrumentListClient client,
    EquityDirectorySourceRecordRepository records
) : LseInstrumentListProductSource(client, records)
{
    public const string Key = "lse-etp";

    public override string SourceKey => Key;
    protected override IReadOnlyList<string> Sheets { get; } =
    [LseInstrumentListParser.ExchangeTradedFundsSheet];
    protected override string EvidenceSource => "lse-instrument-list-etfs-v1";
    protected override string Noun => "ETF";
    protected override string PayloadLines => "Funds";
}
