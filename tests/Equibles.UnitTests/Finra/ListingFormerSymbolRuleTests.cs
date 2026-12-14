using Equibles.Finra.HostedService.Services;
using static Equibles.Finra.HostedService.Services.ListingFormerSymbolRule;
using static Equibles.Finra.HostedService.Services.ListingSymbolStartRule;

namespace Equibles.UnitTests.Finra;

// Dates read from production: the listing's issuer's cover-page statements of each symbol, other
// issuers' statements of the same symbols, and the first stored daily row under the current symbol.
public class ListingFormerSymbolRuleTests
{
    private static readonly Guid Own = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    private static DateOnly D(string date) => DateOnly.Parse(date);

    private static (string Symbol, SymbolClaim Claim) Stated(
        string symbol,
        Guid issuer,
        string first,
        string last
    ) => (symbol, new SymbolClaim(issuer, D(first), D(last)));

    // The issuer's statements are the same-title symbols; it states the current symbol from its
    // first statement until today.
    private static IReadOnlyList<Span> SpansOf(
        string current,
        string currentFirst,
        string firstRow,
        params (string Symbol, SymbolClaim Claim)[] statements
    ) =>
        Derive(
            current,
            statements
                .Where(statement => statement.Claim.EquityIssuerId == Own)
                .Select(statement => statement.Symbol)
                .ToList(),
            Own,
            statements
                .Append(Stated(current, Own, currentFirst, "2026-11-01"))
                .ToLookup(
                    statement => statement.Symbol,
                    statement => statement.Claim,
                    StringComparer.Ordinal
                ),
            firstRow == null ? null : D(firstRow)
        );

    [Theory]
    [InlineData(
        "HWM",
        "ARNC",
        "2020-01-17",
        "2020-03-26",
        "2020-04-06",
        "2020-04-01",
        "2020-03-31"
    )]
    [InlineData(
        "AXON",
        "AAXN",
        "2020-01-03",
        "2020-11-06",
        "2021-02-03",
        "2021-01-26",
        "2021-01-25"
    )]
    [InlineData(
        "BALL",
        "BLL",
        "2020-02-06",
        "2022-05-05",
        "2022-06-29",
        "2022-05-10",
        "2022-05-09"
    )]
    [InlineData("EXE", "CHK", "2020-01-29", "2024-09-26", "2024-10-01", "2024-10-02", "2024-10-01")]
    [InlineData("XYZ", "SQ", "2020-01-31", "2024-11-07", "2025-02-06", "2025-01-21", "2025-01-20")]
    public void Derive_RenameBridgedByTheFirstRowUnderTheNewSymbol_HoldsUntilTheDayBeforeIt(
        string current,
        string former,
        string formerFirst,
        string formerLast,
        string currentFirst,
        string firstRow,
        string heldThrough
    )
    {
        var spans = SpansOf(
            current,
            currentFirst,
            firstRow,
            Stated(former, Own, formerFirst, formerLast)
        );

        spans.Should().Equal(new Span(former, D(formerFirst), D(heldThrough)));
    }

    [Fact]
    public void Derive_RowsUnderTheCurrentSymbolBeforeTheLastStatement_EndTheSpanThere()
    {
        // Another fund's rows sit under the new symbol from a year before the issuer last stated
        // the old one.
        var spans = SpansOf(
            "META",
            "2022-07-27",
            "2021-06-30",
            Stated("FB", Own, "2020-01-29", "2022-06-01")
        );

        spans.Should().Equal(new Span("FB", D("2020-01-29"), D("2021-06-29")));
    }

    [Fact]
    public void Derive_RowsUnderTheCurrentSymbolBeforeTheFormerOnesFirstStatement_ProvesNothing()
    {
        // An earlier holder's rows sit under the new symbol from the start of the stored history.
        var spans = SpansOf(
            "HR",
            "2022-07-21",
            "2020-01-02",
            Stated("HTA", Own, "2020-01-09", "2022-07-19")
        );

        spans.Should().BeEmpty();
    }

    [Fact]
    public void Derive_AnotherIssuerTakesTheSymbolAfterTheRename_StopsTheSpanAtTheLastStatement()
    {
        // Another issuer stated the old symbol two days after the listing's first filing under its
        // new one.
        var spans = SpansOf(
            "TT",
            "2020-03-02",
            "2020-03-02",
            Stated("IR", Own, "2020-01-27", "2020-02-18"),
            Stated("IR", Other, "2020-03-04", "2026-11-01")
        );

        spans.Should().Equal(new Span("IR", D("2020-01-27"), D("2020-02-18")));
    }

    [Fact]
    public void Derive_FirstRowAfterTheCurrentSymbolsFirstStatement_HoldsNoLaterThanTheDayBeforeIt()
    {
        // Another issuer took the old symbol the day the listing first stated its new one, though
        // its own first filing came two months later.
        var spans = SpansOf(
            "NEWC",
            "2021-03-02",
            "2021-03-10",
            Stated("OLDC", Own, "2021-01-10", "2021-03-01"),
            Stated("OLDC", Other, "2021-05-01", "2026-11-01")
        );

        spans.Should().Equal(new Span("OLDC", D("2021-01-10"), D("2021-03-01")));
    }

    [Fact]
    public void Derive_SilenceLongerThanTheBridge_HoldsOnlyUntilTheLastStatement()
    {
        // Four years pass between the last statement of the old symbol and the first row under the
        // new one.
        var spans = SpansOf(
            "ADNH",
            "2025-11-17",
            "2025-10-30",
            Stated("AMCI", Own, "2020-08-10", "2021-02-03"),
            Stated("AMCI", Other, "2021-09-17", "2026-11-01")
        );

        spans.Should().Equal(new Span("AMCI", D("2020-08-10"), D("2021-02-03")));
    }

    [Fact]
    public void Derive_TwoRenamesInARow_BridgesOnlyTheLatest()
    {
        var spans = SpansOf(
            "RNGE",
            "2023-12-14",
            "2023-12-18",
            Stated("VBIO", Own, "2021-08-13", "2021-09-02"),
            Stated("MLCT", Own, "2021-10-12", "2023-11-14"),
            Stated("VBIO", Other, "2026-05-04", "2026-11-01")
        );

        spans
            .Should()
            .Equal(
                new Span("VBIO", D("2021-08-13"), D("2021-09-02")),
                new Span("MLCT", D("2021-10-12"), D("2023-12-17"))
            );
    }

    [Fact]
    public void Derive_TwoSymbolsStatedSideBySideForYears_ProvesNeither()
    {
        var spans = SpansOf(
            "IXAQF",
            "2025-02-21",
            "2024-10-15",
            Stated("IXAQA", Own, "2021-11-22", "2024-11-13"),
            Stated("IXAQ", Own, "2021-11-24", "2024-12-16")
        );

        spans.Should().BeEmpty();
    }

    [Fact]
    public void Derive_StaleStatementOfTheEarlierSymbol_IsCutAtTheNextOnesFirstStatement()
    {
        var spans = SpansOf(
            "NEWC",
            "2021-04-01",
            "2021-04-01",
            Stated("OLDA", Own, "2020-01-10", "2020-06-20"),
            Stated("OLDB", Own, "2020-06-01", "2021-03-01")
        );

        spans
            .Should()
            .Equal(
                new Span("OLDA", D("2020-01-10"), D("2020-05-31")),
                new Span("OLDB", D("2020-06-01"), D("2021-03-31"))
            );
    }

    [Fact]
    public void Derive_SymbolStatedAgainAfterTheCurrentOneBegan_ProvesNothing()
    {
        // The issuer reused its old symbol for a preferred after the rename.
        var spans = SpansOf(
            "NEWC",
            "2022-01-05",
            "2022-01-03",
            Stated("OLDC", Own, "2020-01-10", "2025-03-01")
        );

        spans.Should().BeEmpty();
    }

    [Fact]
    public void Derive_AnotherIssuerStatedTheSymbolMeanwhile_ProvesNothing()
    {
        var spans = SpansOf(
            "NEWC",
            "2021-07-01",
            "2021-07-01",
            Stated("OLDC", Own, "2020-01-10", "2021-06-01"),
            Stated("OLDC", Other, "2020-06-01", "2020-08-01")
        );

        spans.Should().BeEmpty();
    }
}
