using NpgsqlTypes;

namespace Equibles.EquityMarkets.Repositories;

// The one list of FirdsInstrumentRecord's stored columns. The statements that stage, insert, compare and update a row are
// all built from it: a mapped column missing here would never be stored, or its changes never noticed.
internal static class FirdsInstrumentColumns
{
    public static readonly IReadOnlyList<FirdsInstrumentColumn> Key =
    [
        FirdsInstrumentColumn.Of(row => row.Authority, NpgsqlDbType.Text),
        FirdsInstrumentColumn.Of(row => row.Isin, NpgsqlDbType.Text),
        FirdsInstrumentColumn.Of(row => row.Mic, NpgsqlDbType.Text),
    ];

    // What the register states of the line: a difference in any of these is a change.
    public static readonly IReadOnlyList<FirdsInstrumentColumn> Payload =
    [
        FirdsInstrumentColumn.Of(row => row.IssuerRequested, NpgsqlDbType.Boolean),
        FirdsInstrumentColumn.Of(row => row.Lei, NpgsqlDbType.Text),
        FirdsInstrumentColumn.Of(row => row.Cfi, NpgsqlDbType.Text),
        FirdsInstrumentColumn.Of(row => row.Currency, NpgsqlDbType.Text),
        FirdsInstrumentColumn.Of(row => row.FullName, NpgsqlDbType.Text),
        FirdsInstrumentColumn.Of(row => row.ShortName, NpgsqlDbType.Text),
        FirdsInstrumentColumn.Of(row => row.FirstTradeDate, NpgsqlDbType.TimestampTz),
        FirdsInstrumentColumn.Of(row => row.TerminationDate, NpgsqlDbType.TimestampTz),
        FirdsInstrumentColumn.Of(row => row.RelevantCompetentAuthority, NpgsqlDbType.Text),
        FirdsInstrumentColumn.Of(row => row.RelevantTradingVenue, NpgsqlDbType.Text),
    ];

    // Neither moment is part of the payload: every read carries a new ObservedAt, and a replayed end a new RemovedAt.
    public static readonly IReadOnlyList<FirdsInstrumentColumn> All =
    [
        .. Key,
        .. Payload,
        FirdsInstrumentColumn.Of(row => row.RemovedAt, NpgsqlDbType.TimestampTz),
        FirdsInstrumentColumn.Of(row => row.ObservedAt, NpgsqlDbType.TimestampTz),
    ];
}
