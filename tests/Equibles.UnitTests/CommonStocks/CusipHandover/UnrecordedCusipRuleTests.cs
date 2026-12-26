using Equibles.CommonStocks.BusinessLogic.CusipHandover;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

public class UnrecordedCusipRuleTests
{
    private const string Main = "000009100";
    private const string Old = "000001100";
    private const string Middle = "000005100";
    private static readonly Guid Issuer = Guid.NewGuid();

    private readonly List<CusipSpan> _spans =
    [
        new(Main, "CO", new(2024, 10, 2), new(2026, 11, 30)),
        new(Old, "CO", new(2018, 1, 2), new(2024, 10, 1)),
    ];
    private readonly List<(string Symbol, Guid IssuerId, DateOnly FiledOn)> _statements = [];
    private readonly List<(Guid IssuerId, string Cusip)> _records = [(Issuer, Main)];

    [Fact]
    public void Find_NumberEndsWhereAnOwnNumberBegins_IsOfferedWithTheNextOneAndBothQuarterEnds()
    {
        var found = Find().Single();

        found.IssuerId.Should().Be(Issuer);
        found.Cusip.Should().Be(Old);
        found.Symbol.Should().Be("CO");
        (found.IsContinued, found.IsStated).Should().Be((true, false));
        found.FirstSettledOn.Should().Be(new DateOnly(2018, 1, 2));
        found.LastSettledOn.Should().Be(new DateOnly(2024, 10, 1));
        (found.NextCusip, found.NextStartsOn).Should().Be((Main, new DateOnly(2024, 10, 2)));
        found.QuarterBefore.Should().Be(new DateOnly(2024, 9, 30));
        found.QuarterAfter.Should().Be(new DateOnly(2024, 12, 31));
        found.ComparedCusips.Should().Equal(Main);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public void Find_IssuerStatesTheSymbolOfANumberNothingFollows_IsOfferedAndComparedWithItsOwn(
        int daysAfterTheLast,
        bool offered
    )
    {
        _spans[1] = new(Old, "OLD", new(2018, 1, 2), new(2021, 3, 5));
        _statements.Add(("OLD", Issuer, new DateOnly(2021, 3, 5).AddDays(daysAfterTheLast)));

        var found = Find();

        found.Should().HaveCount(offered ? 1 : 0);
        if (!offered)
            return;
        (found[0].IsStated, found[0].IsContinued).Should().Be((true, false));
        found[0].NextCusip.Should().BeNull();
        found[0].Chain.Should().BeEmpty();
        found[0].QuarterBefore.Should().Be(new DateOnly(2020, 12, 31));
        found[0].QuarterAfter.Should().Be(new DateOnly(2021, 3, 31));
        found[0].ComparedCusips.Should().Equal(Main);
    }

    [Fact]
    public void Find_AnotherIssuerHoldsTheNumber_IsNoCandidate()
    {
        _records.Add((Guid.NewGuid(), Old));

        Find().Should().BeEmpty();
    }

    [Theory]
    [InlineData(30, 0)]
    [InlineData(31, 1)]
    public void Find_NumberGoneBeforeTheFirstStoredQuarter_IsNoCandidate(int lastDay, int expected)
    {
        _spans[0] = new(Main, "CO", new(2020, 4, 1), new(2026, 11, 30));
        _spans[1] = new(Old, "CO", new(2018, 1, 2), new(2020, 3, lastDay));

        Find().Should().HaveCount(expected);
    }

    [Fact]
    public void Find_NextNumberReplacedBeforeTheQuarterEnd_PointsAtTheOneAliveThen()
    {
        _spans[0] = new(Main, "CO", new(2024, 11, 20), new(2026, 11, 30));
        _spans.Add(new(Middle, "CO", new(2024, 10, 2), new(2024, 11, 19)));

        var found = Find().Single(row => row.Cusip == Old);

        found.NextCusip.Should().Be(Middle);
        found.NextStartsOn.Should().Be(new DateOnly(2024, 10, 2));
        found.NextCusipAtQuarterAfter.Should().Be(Main);
        found.ComparedCusips.Should().Equal(Main);
        found
            .Chain.Should()
            .Equal(new(Middle, new(2024, 10, 2)), new ChainedCusip(Main, new(2024, 11, 20)));
    }

    [Fact]
    public void Find_NextNumberReplacedAfterTheQuarterEnd_PointsAtTheNextOne()
    {
        _spans[0] = new(Main, "CO", new(2025, 1, 6), new(2026, 11, 30));
        _spans.Add(new(Middle, "CO", new(2024, 10, 2), new(2025, 1, 3)));

        var found = Find().Single(row => row.Cusip == Old);

        found.NextCusipAtQuarterAfter.Should().Be(Middle);
        found.ComparedCusips.Should().Equal(Middle, Main);
    }

    [Fact]
    public void Find_NextNumberReplacedAfterTheWindow_ComparesTheNextOneOnly()
    {
        _spans[0] = new(Main, "CO", new(2025, 10, 1), new(2026, 11, 30));
        _spans.Add(new(Middle, "CO", new(2024, 10, 2), new(2025, 9, 30)));

        var found = Find().Single(row => row.Cusip == Old);

        found.ComparedCusips.Should().Equal(Middle);
        found.Chain.Select(next => next.Cusip).Should().Equal(Middle, Main);
    }

    [Fact]
    public void Find_NextNumberBeginsOnAQuarterEnd_TakesThatDayAsTheQuarterAfter()
    {
        _spans[0] = new(Main, "CO", new(2024, 9, 30), new(2026, 11, 30));
        _spans[1] = new(Old, "CO", new(2018, 1, 2), new(2024, 9, 27));

        var found = Find().Single();

        found.QuarterBefore.Should().Be(new DateOnly(2024, 6, 30));
        found.QuarterAfter.Should().Be(new DateOnly(2024, 9, 30));
    }

    [Theory]
    [InlineData("2024-10-01", "2024-03-31")]
    [InlineData("2024-09-27", "2024-03-31")]
    [InlineData("2024-06-28", "2023-12-31")]
    public void ComparedQuarters_StartTwoBeforeTheEarlierDayAndEndThreeAfterTheQuarterAfter(
        string lastDay,
        string first
    )
    {
        var quarters = UnrecordedCusipRule.ComparedQuarters(
            new(2024, 9, 30),
            DateOnly.Parse(lastDay),
            new(2024, 12, 31)
        );

        quarters[0].Should().Be(DateOnly.Parse(first));
        quarters[^1].Should().Be(new DateOnly(2025, 9, 30));
        quarters.Should().OnlyContain(day => day.AddDays(1).Day == 1 && day.Month % 3 == 0);
    }

    private IReadOnlyList<UnrecordedCusip> Find() =>
        new UnrecordedCusipRule(
            new CusipSpanArchive(_spans),
            new Dictionary<Guid, (string, string)> { [Issuer] = ("CO", Main) },
            _records.ToLookup(row => row.IssuerId, row => row.Cusip),
            _records.ToLookup(row => row.Cusip, row => row.IssuerId)
        ).Find(_statements.ToLookup(row => row.Symbol, row => (row.IssuerId, row.FiledOn)));
}
