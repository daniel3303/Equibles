using System.Text;
using Equibles.Sec.FinancialFacts.BusinessLogic;

namespace Equibles.UnitTests.Esef;

/// <summary>The work one report may cause, counted and not timed.</summary>
public class EsefRewriteBudgetTests
{
    // Sixteen letters have 65,536 spellings. Trying each new name from the start took billions of steps.
    [Fact]
    public void Separate_EverySpellingOfALongPrefix_StopsAfterTheFirstNames()
    {
        var html = With(
            EsefCaseOnlyPrefixTests
                .Spellings("abcdefghijklmnop")
                .Select((name, i) => $"<p xmlns:{name}=\"https://issuer.example/{i}\"/>")
        );
        var budget = new EsefRewriteBudget(html.Length);

        EsefCaseOnlyPrefixes.Separate(html, budget, out var refusal).Should().BeNull();

        refusal.Rule.Should().Be("too-many-prefixes");
        budget.Names.Should().Be(EsefRewriteBudget.MaximumNames + 1);
        budget.Declarations.Should().BeLessThanOrEqualTo(EsefRewriteBudget.MaximumNames + 1);
        budget.Candidates.Should().Be(0);
        budget.Written.Should().Be(0);
    }

    [Fact]
    public void Separate_ManyTakenNames_TriesEachOnlyOnce()
    {
        const int spellings = 60;
        const int taken = 1_000;
        var html = With(
            EsefCaseOnlyPrefixTests
                .Spellings("reference")
                .Take(spellings)
                .Concat(Enumerable.Range(2, taken).Select(number => $"reference{number}"))
                .Select((name, i) => $"<p xmlns:{name}=\"https://issuer.example/{i}\"/>")
        );
        var budget = new EsefRewriteBudget(html.Length);

        var copy = EsefCaseOnlyPrefixes.Separate(html, budget, out var refusal);

        refusal.Should().BeNull();
        copy.Should().NotBeNull();
        // The taken names once for the whole group, then one new name for each spelling but the kept one, and one for
        // the report's own ref.
        budget.Candidates.Should().Be(taken + spellings - 1 + 1);
    }

    [Fact]
    public void Separate_MoreSpellingsThanAReportCanNeed_IsRefusedBeforeAnyCopy()
    {
        var html = With(
            EsefCaseOnlyPrefixTests
                .Spellings("reference")
                .Take(EsefRewriteBudget.MaximumClashes + 1)
                .Select((name, i) => $"<p xmlns:{name}=\"https://issuer.example/{i}\"/>")
        );
        var budget = new EsefRewriteBudget(html.Length);

        EsefCaseOnlyPrefixes.Separate(html, budget, out var refusal).Should().BeNull();

        refusal.Rule.Should().Be("too-many-prefixes");
        budget.Candidates.Should().Be(0);
        budget.Written.Should().Be(0);
    }

    [Fact]
    public void Separate_CopyFarLongerThanItsReport_IsRefused()
    {
        // Each of these characters is escaped to four.
        var html = With([new string('>', 400_000)]);
        var budget = new EsefRewriteBudget(html.Length);

        EsefCaseOnlyPrefixes.Separate(html, budget, out var refusal).Should().BeNull();

        refusal.Rule.Should().Be("too-many-prefixes");
        EsefCaseOnlyPrefixes.Separate(Encoding.UTF8.GetBytes(html), out refusal).Should().BeNull();
        refusal.Rule.Should().Be("too-many-prefixes");
    }

    [Fact]
    public void Declare_PastTheLimit_Refuses()
    {
        var budget = new EsefRewriteBudget(0);
        for (var i = 0; i < EsefRewriteBudget.MaximumDeclarations; i++)
        {
            budget.Declare();
        }
        budget.Refusal.Should().BeNull();

        FluentActions.Invoking(budget.Declare).Should().Throw<InvalidDataException>();

        budget.Refusal.Rule.Should().Be("too-many-prefixes");
    }

    private static string With(IEnumerable<string> markup) =>
        EsefCaseOnlyPrefixTests.Report().Replace("<div>", "<div>" + string.Concat(markup));
}
