using Equibles.CommonStocks.Repositories;
using Equibles.Integrations.Lse;

namespace Equibles.EquityMarkets.HostedService.Services;

// London's exchange-traded commodities and notes, from the instrument list's ETC and ETN sheets, reconciled apart from
// its funds. The sheet a line sits on never decides its kind: the gate admits a line only when FIRDS records it as a live
// product on the market (CFI EY, a note), so the many lines FCA files as debt are refused, never stored at a guess.
public class LseExchangeTradedCommodityAndNoteSource(
    LseInstrumentListClient client,
    EquityDirectorySourceRecordRepository records
) : LseInstrumentListProductSource(client, records)
{
    public const string Key = "lse-etc-etn";

    public override string SourceKey => Key;
    protected override IReadOnlyList<string> Sheets { get; } =
    [
        LseInstrumentListParser.ExchangeTradedCommoditiesSheet,
        LseInstrumentListParser.ExchangeTradedNotesSheet,
    ];
    protected override string EvidenceSource => "lse-instrument-list-etcs-etns-v1";
    protected override string Noun => "ETC and ETN";
    protected override string PayloadLines => "Products";
}
