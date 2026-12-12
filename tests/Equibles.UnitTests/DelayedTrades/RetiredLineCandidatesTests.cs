using Equibles.DelayedTrades.BusinessLogic.RetiredLines;
using Equibles.Integrations.Esma;
using Equibles.Integrations.Esma.Models;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: a retired line is a register record of the market's venue itself, with a valid LEI, terminated on or after
/// the market's floor and before its local day; an ISIN recorded twice for the venue is refused and counted.
/// </summary>
public class RetiredLineCandidatesTests
{
    private static readonly DateOnly Floor = new(2020, 1, 1);

    internal static List<TerminatedLineRecord> Recorded()
    {
        var records = new List<TerminatedLineRecord>();
        EsmaTerminatedLineRegister.Parse(
            File.ReadAllText(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "EquityMarkets",
                    "Firds",
                    "register.terminated.XWAR.json"
                )
            ),
            new Uri("https://registers.esma.europa.eu/solr/esma_registers_firds/select"),
            ["XWAR"],
            records,
            []
        );
        return records;
    }

    [Fact]
    public void Select_KeepsTheVenuesTerminatedLinesOldestFirst()
    {
        var selected = RetiredLineCandidates.Select(
            Recorded(),
            "XWAR",
            Floor,
            new DateOnly(2026, 12, 11),
            out var ambiguous
        );

        selected
            .Select(record => record.Isin)
            .Should()
            .Equal("DE000TLX1005", "GB00B1YKG049", "PLALMTL00023");
        ambiguous.Should().Be(0);
    }

    [Fact]
    public void Select_ALineTerminatedOnTheLocalDayOrLater_IsNoDelistingYet()
    {
        var selected = RetiredLineCandidates.Select(
            Recorded(),
            "XWAR",
            Floor,
            new DateOnly(2023, 11, 27),
            out _
        );

        selected.Select(record => record.Isin).Should().NotContain("PLALMTL00023");
    }

    [Fact]
    public void Select_ALineBeforeTheFloor_OnAnotherVenue_OrWithoutALei_IsNotRead()
    {
        var records = Recorded();
        var talanx = records.Single(record => record.Isin == "DE000TLX1005");
        records.Add(talanx with { Isin = "PLELZAB00010", Mic = "XNCO" });
        records.Add(talanx with { Isin = "PLTIM0000016", Lei = null });

        var selected = RetiredLineCandidates.Select(
            records,
            "XWAR",
            new DateOnly(2022, 1, 1),
            new DateOnly(2026, 12, 11),
            out _
        );

        selected
            .Select(record => record.Isin)
            .Should()
            .Equal(["GB00B1YKG049", "PLALMTL00023"], "Talanx left Warsaw in 2021");
    }

    [Fact]
    public void Select_AnIsinRecordedTwiceOnTheVenue_IsRefusedAndCounted()
    {
        var records = Recorded();
        var alumetal = records.Single(record => record.Isin == "PLALMTL00023");
        records.Add(alumetal with { TerminatedAt = alumetal.TerminatedAt.AddYears(-1) });

        var selected = RetiredLineCandidates.Select(
            records,
            "XWAR",
            Floor,
            new DateOnly(2026, 12, 11),
            out var ambiguous
        );

        selected.Select(record => record.Isin).Should().NotContain("PLALMTL00023");
        ambiguous.Should().Be(1);
    }
}
