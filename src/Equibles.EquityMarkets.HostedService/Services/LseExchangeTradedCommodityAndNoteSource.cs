using Equibles.CommonStocks.Repositories;
using Equibles.Integrations.Lse;

namespace Equibles.EquityMarkets.HostedService.Services;

// London's exchange-traded commodities and notes, from the instrument list's ETC and ETN sheets, reconciled apart from
// its funds. The sheet alone never admits a line: FIRDS must also record its ISIN live on the market, as a note (CFI EY)
// or, as FCA files most of them, as debt (CFI D); the two statements together make it an exchange-traded note.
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
    protected override bool ListsCommoditiesAndNotes => true;
}
