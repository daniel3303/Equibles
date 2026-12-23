using Equibles.EquityMarkets.BusinessLogic.Firds;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;

namespace Equibles.UnitTests.EquityMarkets;

// Contract: the register proves a succession only when nothing else fits, so each condition, removed alone, refuses.
// Every row is one the European register filed, as read on 23 December 2026.
public class RegisterSuccessionEvidenceTests
{
    private static readonly DateTime Now = Utc("2026-12-23T12:00:00Z");
    private static readonly EquityMarket Xetra = EquityMarketCatalog.TryGet("xetra");
    private static readonly EquityMarket Stockholm = EquityMarketCatalog.TryGet("nasdaq-stockholm");
    private static readonly EquityMarket Helsinki = EquityMarketCatalog.TryGet("nasdaq-helsinki");

    private const string AlzchemLei = "8945004EL7WZK3ERG181";
    private const string SveafastigheterLei = "636700W1VM86O2G2AA36";
    private const string CommerzbankLei = "851WYGNLUQLFZBSYGB56";
    private const string CeconomyLei = "5299001X9L42HXEBCZ51";
    private const string RevenioLei = "743700I27E0FWSXLKK04";
    private const string KeskoLei = "743700OX6HSVMCAHPB95";

    private static FirdsInstrumentRecord[] Alzchem() =>
        [
            Row(
                "DE000A2YNT30",
                "XETA",
                AlzchemLei,
                "ESVUFB",
                "2019-07-01T05:00:00Z",
                "2026-09-16T21:59:59Z",
                removed: "2026-10-17T10:24:24Z"
            ),
            Row("DE000A41YHG1", "XETA", AlzchemLei, "ESVUFR", "2026-09-17T05:00:00Z"),
        ];

    private static FirdsInstrumentRecord[] Sveafastigheter() =>
        [
            .. from mic in new[] { "XSTO", "DSTO", "MSTO" }
            select Row(
                "SE0022243812",
                mic,
                SveafastigheterLei,
                "ESVUFR",
                mic == "XSTO" ? "2025-06-18T06:00:00Z" : "2024-10-18T06:00:00Z",
                "2026-09-17T23:59:59Z",
                "SEK"
            ),
            Row(
                "SE0022243812",
                "SSME",
                SveafastigheterLei,
                "ESVUFR",
                "2024-10-18T06:00:00Z",
                "2025-06-17T23:59:59Z",
                "SEK"
            ),
            .. from mic in new[] { "XSTO", "DSTO", "MSTO" }
            select Row(
                "SE0029856053",
                mic,
                SveafastigheterLei,
                "ESVUFR",
                "2026-09-18T06:00:00Z",
                currency: "SEK"
            ),
        ];

    [Fact]
    public void AShareThatOpensTheSessionAfterItsOnlyPredecessorEnded_ContinuesIt()
    {
        Prove(Xetra, Alzchem()).Should().Be((new DateOnly(2026, 9, 17), "XETA"));
        Prove(Stockholm, Sveafastigheter())
            .Should()
            .Be((new DateOnly(2026, 9, 18), "XSTO"), "the board it left in 2025 ended long before");
    }

    // medondo's old line ended on Friday 23 October and its new one opened on Monday the 26th.
    [Fact]
    public void AWeekendBetweenTheTwoLines_IsTheNextSession()
    {
        var rows = new[]
        {
            Row(
                "DE0008131350",
                "XETB",
                "529900NZYUC5IBOIDC88",
                "ESVUFB",
                "2021-02-01T06:00:00Z",
                "2026-10-23T21:59:59Z"
            ),
            Row(
                "DE000A41YGH1",
                "XETB",
                "529900NZYUC5IBOIDC88",
                "ESVUFB",
                "2026-10-26T06:00:00Z"
            ),
        };

        Prove(Xetra, rows).Should().Be((new DateOnly(2026, 10, 26), "XETB"));
    }

    public static TheoryData<string, Action<FirdsInstrumentRecord, FirdsInstrumentRecord>> Broken =>
        new()
        {
            { "another issuer", (_, now) => now.Lei = CommerzbankLei },
            { "no issuer stated", (old, now) => old.Lei = now.Lei = null },
            { "another currency", (_, now) => now.Currency = "USD" },
            { "another class", (_, now) => now.Cfi = "EPVUFR" },
            { "another voting right", (_, now) => now.Cfi = "ESRUFR" },
            { "both without a vote", (old, now) => old.Cfi = now.Cfi = "ESNUFR" },
            { "both without a stated vote", (old, now) => old.Cfi = now.Cfi = "ESXXXX" },
            { "both preferred", (old, now) => old.Cfi = now.Cfi = "EPVUFB" },
            { "no class filed", (old, _) => old.Cfi = null },
            { "the old line still trades", (old, _) => old.TerminationDate = null },
            {
                "a session between them",
                (old, _) => old.TerminationDate = Utc("2026-09-15T21:59:59Z")
            },
            {
                "both trade on one day",
                (old, _) => old.TerminationDate = Utc("2026-09-17T21:59:59Z")
            },
            {
                "the new line has a last day",
                (_, now) => now.TerminationDate = Utc("2027-01-20T22:59:59Z")
            },
            { "the new line has left the register", (_, now) => now.RemovedAt = Now },
            { "the new line states no first day", (_, now) => now.FirstTradeDate = null },
            { "the new line is on another board", (_, now) => now.Mic = "XETB" },
            { "another register", (_, now) => now.Authority = "FCA" },
            { "the old line states no first day", (old, _) => old.FirstTradeDate = null },
        };

    [Theory]
    [MemberData(nameof(Broken))]
    public void OneConditionShort_ProvesNothing(
        string because,
        Action<FirdsInstrumentRecord, FirdsInstrumentRecord> change
    )
    {
        var rows = Alzchem();
        change(rows[0], rows[1]);

        Prove(Xetra, rows).Should().BeNull(because);
    }

    [Fact]
    public void ALineThatHasNotOpenedYet_ProvesNothing() =>
        Prove(Xetra, Alzchem(), Utc("2026-09-16T23:00:00Z")).Should().BeNull();

    // Another equity line of the company at the moment of the swap, whatever its class, leaves open which one goes on; one
    // that ended before or opened after says nothing about it.
    [Theory]
    [InlineData("ESVUFB", "2013-04-24T05:00:00Z", null, false)]
    [InlineData("EPNUFB", "2013-04-24T05:00:00Z", null, false)]
    [InlineData("ESXXXX", "2026-09-17T05:00:00Z", null, false)]
    [InlineData("ESVUFB", null, null, false)]
    [InlineData("ESVUFB", "2013-04-24T05:00:00Z", "2026-09-16T21:59:59Z", false)]
    [InlineData("ESVUFB", "2013-04-24T05:00:00Z", "2026-09-15T21:59:59Z", true)]
    [InlineData("ESVUFB", "2026-09-18T05:00:00Z", null, true)]
    [InlineData("RSXXXX", "2013-04-24T05:00:00Z", null, true)]
    public void AnotherLineOfTheCompanyBesideThem_ProvesNothing(
        string cfi,
        string first,
        string ended,
        bool proven
    ) =>
        Prove(Xetra, [.. Alzchem(), Row("DE000CBK1001", "XETA", AlzchemLei, cfi, first, ended)])
            .HasValue.Should()
            .Be(proven);

    // The new ISIN may be quoted elsewhere a day early, never earlier on this market, and never before the old line itself.
    [Theory]
    [InlineData("ESMA", "FRAA", "2026-09-15T05:00:00Z", true)]
    [InlineData("FCA", "XETB", "2026-09-15T05:00:00Z", false)]
    [InlineData("ESMA", "XETB", "2026-09-15T05:00:00Z", false)]
    [InlineData("ESMA", "FRAA", "2010-01-04T06:00:00Z", false)]
    public void AnEarlierRowOfTheNewIsin_ProvesNothingWhereItIsNoLongerNew(
        string authority,
        string mic,
        string first,
        bool proven
    )
    {
        var earlier = Row("DE000A41YHG1", mic, AlzchemLei, "ESVUFR", first);
        earlier.Authority = authority;

        Prove(Xetra, [.. Alzchem(), earlier]).HasValue.Should().Be(proven);
    }

    [Fact]
    public void AnOldLineThatTradesOnOnAnotherBoard_ProvesNothing() =>
        Prove(
                Xetra,
                [
                    .. Alzchem(),
                    Row("DE000A2YNT30", "XETB", AlzchemLei, "ESVUFB", "2019-07-01T05:00:00Z"),
                ]
            )
            .Should()
            .BeNull();

    // Shares tendered in a takeover (Commerzbank, Ceconomy) and shares not yet equal to the rest (Revenio, Kesko) have a
    // line of their own for a while. When it ends, the company's share beside it did not replace it.
    [Theory]
    [InlineData("commerzbank")]
    [InlineData("ceconomy")]
    [InlineData("revenio")]
    [InlineData("kesko-b")]
    [InlineData("kesko-a")]
    public void ATemporaryLineBesideTheShare_IsNeverReplacedByIt(string company)
    {
        const string end = "2026-12-03T23:59:59Z";
        var (market, rows) = company switch
        {
            "commerzbank" => (
                Xetra,
                new[]
                {
                    Row(
                        "DE000A41YE64",
                        "XETA",
                        "213800R54EFFINMY1P02",
                        "ESXXXX",
                        "2026-05-08T05:00:00Z",
                        "2026-11-26T22:59:59Z"
                    ),
                    Row("DE000CBK1001", "XETA", CommerzbankLei, "ESVUFB", "2013-04-24T05:00:00Z"),
                }
            ),
            "ceconomy" => (
                Xetra,
                [
                    Row(
                        "DE000A40ZVV0",
                        "XETA",
                        CeconomyLei,
                        "ESVUFB",
                        "2025-09-04T05:00:00Z",
                        "2026-11-09T22:59:59Z"
                    ),
                    Row("DE0007257503", "XETA", CeconomyLei, "ESVUFB", "1997-11-28T06:00:00Z"),
                ]
            ),
            "revenio" => (
                Helsinki,
                [
                    Row(
                        "FI4000614938",
                        "XHEL",
                        RevenioLei,
                        "ESNUFR",
                        "2026-09-29T06:00:00Z",
                        "2026-10-16T23:59:59Z"
                    ),
                    Row("FI0009010912", "XHEL", RevenioLei, "ESVUFR", "2001-10-01T06:00:00Z"),
                ]
            ),
            "kesko-b" => (
                Helsinki,
                [
                    Row("FI4000625488", "XHEL", KeskoLei, "ESNUFR", "2026-11-13T07:00:00Z", end),
                    Row("FI0009000202", "XHEL", KeskoLei, "ESVUFR", "1960-05-15T07:00:00Z"),
                    Row("FI0009007900", "XHEL", KeskoLei, "ESEUFR", "1999-06-01T06:00:00Z"),
                ]
            ),
            _ => (
                Helsinki,
                [
                    Row("FI4000625488", "XHEL", KeskoLei, "ESNUFR", "2026-11-13T07:00:00Z", end),
                    Row("FI0009007900", "XHEL", KeskoLei, "ESEUFR", "1999-06-01T06:00:00Z"),
                    Row("FI0009000202", "XHEL", KeskoLei, "ESVUFR", "1960-05-15T07:00:00Z"),
                ]
            ),
        };

        Prove(market, rows).Should().BeNull();
    }

    // A register that restates the company's own share as first admitted the day its temporary line closed still files it
    // elsewhere from long before.
    [Fact]
    public void ACompanysOwnShareComingBack_IsNotTheTemporaryLinesSuccessor() =>
        Prove(
                Xetra,
                [
                    Row(
                        "DE000A40ZVV0",
                        "XETA",
                        CeconomyLei,
                        "ESVUFB",
                        "2025-09-04T05:00:00Z",
                        "2026-11-09T22:59:59Z"
                    ),
                    Row("DE0007257503", "XETA", CeconomyLei, "ESVUFB", "2026-11-10T06:00:00Z"),
                    Row("DE0007257503", "FRAA", CeconomyLei, "ESVUFB", "1997-11-28T06:00:00Z"),
                ]
            )
            .Should()
            .BeNull();

    // The first two ISINs in the rows are the line that ended and the one asked about.
    private static (DateOnly EffectiveOn, string Venue)? Prove(
        EquityMarket market,
        FirdsInstrumentRecord[] rows,
        DateTime? now = null
    )
    {
        var isins = rows.Select(row => row.Isin).Distinct().ToArray();
        return RegisterSuccessionEvidence.Prove(market, isins[0], isins[1], rows, now ?? Now);
    }

    private static DateTime Utc(string time) => DateTimeOffset.Parse(time).UtcDateTime;

    private static FirdsInstrumentRecord Row(
        string isin,
        string mic,
        string lei,
        string cfi,
        string first,
        string ended = null,
        string currency = "EUR",
        string removed = null
    ) =>
        new()
        {
            Authority = "ESMA",
            Isin = isin,
            Mic = mic,
            Lei = lei,
            Cfi = cfi,
            Currency = currency,
            FirstTradeDate = first == null ? null : Utc(first),
            TerminationDate = ended == null ? null : Utc(ended),
            RemovedAt = removed == null ? null : Utc(removed),
        };
}
