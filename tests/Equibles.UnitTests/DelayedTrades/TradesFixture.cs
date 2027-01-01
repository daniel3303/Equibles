using System.IO.Compression;
using System.Security.Cryptography;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Euronext.DelayedTrades;

namespace Equibles.UnitTests.DelayedTrades;

// The committed fixture is the CSV; the served file is a zip with one entry, so tests zip it the same way.
internal static class TradesFixture
{
    public const string LisbonExcerpt = "Trades_Equities.lisbon-excerpt.csv";
    public const string HeaderOnly = "Trades_Equities.header-only.csv";
    public const string AmsterdamEquitiesExcerpt = "Trades_Equities.amsterdam-excerpt.csv";
    public const string AmsterdamFundsExcerpt = "Trades_ETFSFunds.amsterdam-excerpt.csv";
    public const string AmsterdamCurrentEquitiesExcerpt =
        "Trades_Equities.amsterdam-current-excerpt.csv";
    public const string MilanEquitiesExcerpt = "Trades_Equities.milan-excerpt.csv";
    public const string MilanFundsExcerpt = "Trades_ETFSFunds.milan-excerpt.csv";
    public static readonly DateTime FetchedAt = new(2026, 9, 16, 3, 54, 32, DateTimeKind.Utc);

    // The morning after the Amsterdam excerpts' session of 2026-12-08.
    public static readonly DateTime AmsterdamFetchedAt = new(
        2026,
        12,
        9,
        5,
        0,
        0,
        DateTimeKind.Utc
    );

    public static string Csv(string name) =>
        System.IO.File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Euronext", "Trades", name)
        );

    public static byte[] Zip(string csv, string entryName = EuronextTradesFileParser.EntryName)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            // Fixed, so the same CSV is always the same bytes: an entry is otherwise stamped with the time it was made.
            var entry = archive.CreateEntry(entryName);
            entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(csv);
        }
        return stream.ToArray();
    }

    public static DelayedTradeFile Served(
        byte[] zip,
        DelayedTradeWindow window = DelayedTradeWindow.PreviousSession,
        DateTime? fetchedAt = null,
        string location = "LIS",
        EuronextTradesFileKind kind = EuronextTradesFileKind.Equities
    ) =>
        new(
            EuronextDelayedTradeTerms.SourceKey,
            location,
            window,
            DelayedTradeFetchOutcome.Served,
            EuronextDelayedTradeSource.FileUrl(location, window, kind).ToString(),
            EuronextDelayedTradeTerms.TermsUrl,
            Convert.ToHexStringLower(SHA256.HashData(zip)),
            zip.Length,
            fetchedAt ?? FetchedAt,
            zip
        );

    public static DelayedTradeFile Lisbon(
        DelayedTradeWindow window = DelayedTradeWindow.PreviousSession,
        DateTime? fetchedAt = null
    ) => Served(Zip(Csv(LisbonExcerpt)), window, fetchedAt);

    // Amsterdam's equities file with its funds file beside it, as the source fetches one window; a funds file not
    // served is the venue's answer to a window in which no fund traded.
    public static DelayedTradeFile Amsterdam(
        DelayedTradeWindow window = DelayedTradeWindow.PreviousSession,
        DateTime? fetchedAt = null,
        bool fundsServed = true
    )
    {
        var at = fetchedAt ?? AmsterdamFetchedAt;
        return WithFunds(
            Served(Zip(Csv(AmsterdamEquitiesExcerpt)), window, at, "AMS"),
            fundsServed ? Funds(AmsterdamFundsExcerpt) : FundsNotServed()
        );
    }

    // An equities file with a funds file beside it, the funds file stated for the same location, window and fetch.
    public static DelayedTradeFile WithFunds(
        DelayedTradeFile equities,
        Func<DelayedTradeFile, DelayedTradeFile> funds
    ) => equities with { Companions = [funds(equities)] };

    public static Func<DelayedTradeFile, DelayedTradeFile> Funds(
        string csv,
        string entryName = EuronextTradesFileParser.FundsEntryName
    ) => equities => FundsServing(Zip(Csv(csv), entryName))(equities);

    public static Func<DelayedTradeFile, DelayedTradeFile> FundsServing(byte[] body) =>
        equities =>
            Served(
                body,
                equities.Window,
                equities.FetchedAtUtc,
                equities.LocationCode,
                EuronextTradesFileKind.Funds
            );

    public static Func<DelayedTradeFile, DelayedTradeFile> FundsNotServed() =>
        equities => new DelayedTradeFile(
            EuronextDelayedTradeTerms.SourceKey,
            equities.LocationCode,
            equities.Window,
            DelayedTradeFetchOutcome.NoSession,
            FundsUrl(equities),
            EuronextDelayedTradeTerms.TermsUrl,
            null,
            0,
            equities.FetchedAtUtc,
            null
        );

    // What the source returns for a funds file it could not fetch (a refusal, a server error past its retries).
    public static Func<DelayedTradeFile, DelayedTradeFile> FundsFailing(Exception failure) =>
        equities => new DelayedTradeFile(
            EuronextDelayedTradeTerms.SourceKey,
            equities.LocationCode,
            equities.Window,
            DelayedTradeFetchOutcome.Unreadable,
            FundsUrl(equities),
            EuronextDelayedTradeTerms.TermsUrl,
            null,
            0,
            equities.FetchedAtUtc,
            null
        )
        {
            Failure = failure,
        };

    private static string FundsUrl(DelayedTradeFile equities) =>
        EuronextDelayedTradeSource
            .FileUrl(equities.LocationCode, equities.Window, EuronextTradesFileKind.Funds)
            .ToString();
}
