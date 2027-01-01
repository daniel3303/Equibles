using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Euronext.DelayedTrades;

namespace Equibles.UnitTests.DelayedTrades;

// The recorded Lisbon session of 2026-09-15 as the venue serves it while it grows: only its real rows, those published
// by a given moment, in file order. Another session's file is the same rows restated to that date.
internal static class RecordedLisbon
{
    public static readonly DateOnly Session = new(2026, 9, 15);

    // 16:51 Lisbon is the completion time and 17:05 the end of the intraday window, an hour earlier in UTC.
    public static readonly DateTime FirstClosingPoll = At(15, 52);
    public static readonly DateTime AfterTheWindow = At(16, 7);

    // The closing auction's own prints were published at 15:35:20 UTC; before it the file ends at 15:28:53.
    public static readonly DateTime BeforeTheAuctionPrints = At(15, 30);

    public static DateTime At(int hour, int minute) =>
        Session.ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Utc);

    public static DelayedTradeFile File(
        DelayedTradeWindow window,
        DateTime fetchedAt,
        DateTime? publishedBy = null,
        DateOnly? session = null,
        params string[] extraRows
    )
    {
        var lines = TradesFixture.Csv(TradesFixture.LisbonExcerpt).TrimEnd('\n').Split('\n');
        var rows = lines
            .Skip(2)
            .Where(line => !line.Contains("SYNTH-", StringComparison.Ordinal))
            .Where(line => publishedBy == null || PublishedAt(line) <= publishedBy);
        var csv =
            string.Join('\n', lines.Take(2).Concat(rows).Concat(extraRows)).Replace(
                $"{Session:yyyy-MM-dd}",
                $"{session ?? Session:yyyy-MM-dd}"
            ) + "\n";
        return TradesFixture.Served(TradesFixture.Zip(csv), window, fetchedAt);
    }

    public static DelayedTradeFile HeaderOnly(DelayedTradeWindow window, DateTime fetchedAt) =>
        TradesFixture.Served(
            TradesFixture.Zip(TradesFixture.Csv(TradesFixture.HeaderOnly)),
            window,
            fetchedAt
        );

    public static DelayedTradeFile Missing(DelayedTradeWindow window, DateTime fetchedAt) =>
        new(
            EuronextDelayedTradeTerms.SourceKey,
            "LIS",
            window,
            DelayedTradeFetchOutcome.NoSession,
            EuronextDelayedTradeSource.FileUrl("LIS", window).ToString(),
            EuronextDelayedTradeTerms.TermsUrl,
            null,
            0,
            fetchedAt,
            null
        );

    private static DateTime PublishedAt(string line) =>
        DateTime.Parse(
            EuronextTradesCsv.Split(line, EuronextTradesFileParser.Header.Length)[1],
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal
        );
}
