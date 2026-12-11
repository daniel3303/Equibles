using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Whether a calculation block ties out to the values a report states, in millions of euros. Schneider's FY2025
/// cash-flow block: cash flows before changes in working capital of 6,748 over eleven lines, five of them weighted -1
/// (income taxes paid 1,418, the 14 of undistributed profits and the 388 of associates impairment among them).
/// </summary>
public class CalculationBlockTests
{
    private static readonly Guid Parent = Guid.NewGuid();
    private static readonly Guid[] Children =
    [
        .. Enumerable.Range(0, 11).Select(_ => Guid.NewGuid()),
    ];

    private static readonly (decimal Weight, decimal Value)[] SchneiderLines =
    [
        (1, 200m),
        (1, 1455m),
        (1, -25m),
        (1, 106m),
        (1, 53m),
        (1, 781m),
        (1, 871m),
        (1, 4351m),
        (-1, 14m),
        (-1, 1418m),
        (-1, -388m),
    ];

    private static readonly CalculationBlock Schneider = new(
        Guid.NewGuid(),
        "http://schneiderelectric.com/xbrl/2025/roles/EtatDesFluxDeTresorerie",
        Parent,
        [
            .. SchneiderLines.Select(
                (line, i) => new CalculationBlock.Child(Children[i], line.Weight)
            ),
        ]
    );

    private static Func<Guid, IReadOnlyCollection<decimal>> Values(
        decimal parent,
        params (int Index, decimal[] Values)[] overrides
    )
    {
        var byId = new Dictionary<Guid, decimal[]> { [Parent] = [parent * 1_000_000m] };
        for (var i = 0; i < SchneiderLines.Length; i++)
            byId[Children[i]] = [SchneiderLines[i].Value * 1_000_000m];
        foreach (var (index, values) in overrides)
            byId[Children[index]] = values;
        return id => byId.TryGetValue(id, out var own) ? own : [];
    }

    [Fact]
    public void Tie_SchneiderFy2025CashFlowBlock_Ties()
    {
        var terms = Schneider.Tie(Values(6748m));

        terms.Should().NotBeNull();
        terms.Should().HaveCount(11);
        terms.Single(term => term.ConceptId == Children[6]).Value.Should().Be(871_000_000m);
    }

    // The figures are whole millions: a step of a million, and a tolerance of half of twelve figures, six steps.
    [Fact]
    public void Tie_ParentOneStepPlusToleranceOff_DoesNotTie()
    {
        Schneider.Tie(Values(6748m + 6m)).Should().NotBeNull();
        Schneider.Tie(Values(6748m + 7m)).Should().BeNull();
        Schneider.Tie(Values(6748m - 7m)).Should().BeNull();
    }

    [Fact]
    public void Tie_ChildWithTwoValues_DoesNotTie()
    {
        Schneider.Tie(Values(6748m, (4, [53_000_000m, 54_000_000m]))).Should().BeNull();
    }

    [Fact]
    public void Tie_ChildStatedTwiceWithOneValue_StillTies()
    {
        Schneider.Tie(Values(6748m, (4, [53_000_000m, 53_000_000m]))).Should().NotBeNull();
    }

    [Fact]
    public void Tie_ParentWithTwoValues_DoesNotTie()
    {
        var values = Values(6748m);
        Schneider
            .Tie(id => id == Parent ? [6_748_000_000m, 6_750_000_000m] : values(id))
            .Should()
            .BeNull();
    }

    [Fact]
    public void Tie_OnlyOneChildStatesAValue_DoesNotTie()
    {
        var block = new CalculationBlock(
            Guid.NewGuid(),
            "role",
            Parent,
            [new(Children[0], 1m), new(Children[1], 1m)]
        );

        block
            .Tie(id =>
                id == Parent ? [100m]
                : id == Children[0] ? [100m]
                : []
            )
            .Should()
            .BeNull();
    }

    // In thousands the step is a thousand: 1,000,000 over 600,000 and 399,000 is a thousand off, within the 1,500
    // tolerance of two figures, and 2,000 off is not. A million step would have let it through.
    [Fact]
    public void Tie_ValuesInThousands_UseAThousandsStep()
    {
        var block = new CalculationBlock(
            Guid.NewGuid(),
            "role",
            Parent,
            [new(Children[0], 1m), new(Children[1], 1m)]
        );

        IReadOnlyCollection<decimal> Of(Guid id, decimal second) =>
            id == Parent ? [1_000_000m]
            : id == Children[0] ? [600_000m]
            : id == Children[1] ? [second]
            : [];

        block.Tie(id => Of(id, 399_000m)).Should().NotBeNull();
        block.Tie(id => Of(id, 398_000m)).Should().BeNull();
    }
}
