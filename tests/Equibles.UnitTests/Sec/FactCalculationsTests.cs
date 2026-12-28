using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.UnitTests.Sec;

/// <summary>Which calculation a selected figure carries, before any tool prints it.</summary>
public sealed class FactCalculationsTests : FactCalculationTestBase
{
    private static readonly FinancialFact Reported = Filed(10m);
    private static readonly FinancialFact Marked = Filed(4m, Mark);
    private static readonly FinancialFact MarkedToo = Filed(3m, Mark);
    private static readonly FinancialFact MarkedOtherwise = Filed(2m, OtherMark);
    private static readonly FinancialFact Untraceable = new() { Value = 1m, Frame = Mark };

    /// <summary>
    /// A worked-out period takes its inputs' notes only where every input, however deep, traces to a filing and at
    /// least two filed figures stand behind it. The rule is written out again here as the tools' hosts apply it, and
    /// every short list of inputs is read both ways.
    /// </summary>
    [Fact]
    public void Behind_EveryShapeOfInputs_MatchesTheStandardForACompleteDerivation()
    {
        FinancialFact[] pool =
        [
            Reported,
            Marked,
            MarkedToo,
            MarkedOtherwise,
            Untraceable,
            null,
            WorkedOut(Reported, Marked),
            WorkedOut(Reported, WorkedOut(MarkedOtherwise, MarkedToo)),
            WorkedOut(Marked, Marked),
            WorkedOut(Marked),
            WorkedOut(),
            WorkedOut(Marked, Untraceable),
            WorkedOut(Marked, WorkedOut(Reported, null)),
        ];
        var calculations = new FactCalculations(new MarkReader(), AnnualFactRows.Empty, []);
        var shapes = pool.Select(a => new[] { a })
            .Concat(pool.SelectMany(a => pool.Select(b => new[] { a, b })))
            .Concat(pool.SelectMany(a => pool.SelectMany(b => pool.Select(c => new[] { a, b, c }))))
            .Append([])
            .ToList();
        var described = 0;

        foreach (var shape in shapes)
        {
            var fact = WorkedOut(shape);
            var notes = calculations.Behind(fact).Select(c => c.Note).ToList();
            notes.Should().BeEquivalentTo(Standard(fact));
            described += notes.Count > 0 ? 1 : 0;
        }

        described.Should().BeInRange(1, shapes.Count - 1);

        static IEnumerable<string> Standard(FinancialFact fact)
        {
            if (fact.WorkedOutFrom is not { Count: >= 2 } sources || !sources.All(Complete))
                return [];
            var filed = FiledBehind(sources).Distinct().ToList();
            return filed.Count < 2 ? [] : filed.Select(Note).Where(note => note != null).Distinct();
        }

        static bool Complete(FinancialFact input) =>
            input switch
            {
                null => false,
                { WorkedOutFrom: { } inputs } => inputs.Count >= 2 && inputs.All(Complete),
                _ => input.Form != null,
            };

        static IEnumerable<FinancialFact> FiledBehind(IEnumerable<FinancialFact> figures) =>
            figures.SelectMany(f =>
                f.WorkedOutFrom is { } inputs ? FiledBehind(inputs) : new[] { f }
            );

        static string Note(FinancialFact fact) => new MarkReader().Of(fact)?.Note;
    }

    [Fact]
    public void Of_ACopyOfAStoredFigure_AsksAboutTheStoredOne()
    {
        var reader = new MarkReader();
        var opposite = Marked
            .Restamped(2024, SecFiscalPeriod.Q4)
            .Restamped(2024, SecFiscalPeriod.H2);
        opposite.Value = -Marked.Value;

        new FactCalculations(reader, AnnualFactRows.Empty, []).Of(opposite).Should().Be(Calculated);

        reader.Asked.Should().ContainSingle().Which.Should().BeSameAs(Marked);
    }

    // A sum is built on a copy of one of its parts, whose own calculation does not explain the sum.
    [Fact]
    public void Of_ACopyHoldingAnotherAmount_HasNone()
    {
        var sum = Marked.Restamped(2024, SecFiscalPeriod.Q4);
        sum.Value += 1m;

        new FactCalculations(new MarkReader(), AnnualFactRows.Empty, [])
            .Behind(sum)
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void Of_AHostsOwnFigure_IsFinal()
    {
        var reader = new MarkReader();
        var plain = Filed(5m, Mark);
        var calculated = Filed(6m);
        var calculations = new FactCalculations(
            reader,
            AnnualFactRows.Empty,
            [
                new NetIncomeReading(
                    [plain, calculated],
                    HostConcepts,
                    new HashSet<FinancialFact>()
                )
                {
                    Calculations = new Dictionary<FinancialFact, FactCalculation>
                    {
                        [calculated] = Estimated,
                    },
                },
            ]
        );

        calculations.Of(plain).Should().BeNull();
        calculations
            .Of(calculated.Restamped(2024, SecFiscalPeriod.Q4))
            .Should()
            .Be(Estimated, "a promoted copy is still the host's figure");
        reader.Asked.Should().BeEmpty();
    }

    // A host can state a copy of the very fact it replaces, whose own calculation must not come back through it.
    [Fact]
    public void Of_AHostsCopyOfACalculatedFact_IsFinalWhereverItIsRead()
    {
        var reader = new MarkReader();
        var stated = Marked.Restamped(2024, SecFiscalPeriod.FullYear);
        var calculations = new FactCalculations(
            reader,
            AnnualFactRows.Empty,
            [new NetIncomeReading([stated], HostConcepts, new HashSet<FinancialFact>())]
        );

        foreach (var figure in new[] { stated, stated.Restamped(2024, SecFiscalPeriod.Q4) })
        {
            calculations.Of(figure).Should().BeNull();
            calculations.Behind(figure).Should().BeEmpty();
            calculations.Behind(WorkedOut(figure, Reported)).Should().BeEmpty();
        }
        reader.Asked.Should().NotContain(Marked);
    }

    private static FinancialFact Filed(decimal value, string frame = null) =>
        new()
        {
            Value = value,
            Frame = frame,
            Form = DocumentType.TenK,
            AccessionNumber = "0000000001-24-000001",
        };

    private static FinancialFact WorkedOut(params FinancialFact[] inputs) =>
        new() { WorkedOutFrom = inputs };
}
