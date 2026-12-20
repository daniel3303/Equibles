using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class FinancialFactSeriesShaperSelectAnnualTests
{
    private const string AnnualReport = "0000000001-26-000012";
    private const string Amendment = "0000000001-26-000031";

    private static readonly Guid Preferred = Guid.NewGuid();
    private static readonly Guid Second = Guid.NewGuid();
    private static readonly Guid Third = Guid.NewGuid();
    private static readonly Guid SecondTwin = Guid.NewGuid();

    private static readonly Dictionary<Guid, int> Priority = new()
    {
        [Preferred] = 0,
        [Second] = 1,
        [SecondTwin] = 1,
        [Third] = 2,
    };

    private static readonly DateOnly YearStart = new(2025, 1, 1);
    private static readonly DateOnly YearEnd = new(2025, 12, 31);
    private static readonly DateOnly Filed = new(2026, 2, 20);

    private static FinancialFact Year(
        decimal value,
        Guid? concept = null,
        string accession = AnnualReport,
        DocumentType form = null,
        DateOnly? filed = null,
        DateOnly? start = null,
        DateOnly? end = null,
        string unit = "USD"
    ) =>
        new()
        {
            FinancialConceptId = concept ?? Preferred,
            Unit = unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = start ?? YearStart,
            PeriodEnd = end ?? YearEnd,
            Value = value,
            FiscalYear = 2025,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = form ?? DocumentType.TenK,
            FiledDate = filed ?? Filed,
            AccessionNumber = accession,
        };

    /// <summary>Selects from several orders of the same rows and requires one identical result.</summary>
    private static AnnualFactSelection SelectInEveryOrder(params FinancialFact[] facts)
    {
        var expected = FinancialFactSeriesShaper.SelectAnnual(facts, Priority);
        var shuffler = new Random(20251231);
        FinancialFact[][] orders =
        [
            [.. facts.Reverse()],
            [.. facts.OrderBy(f => f.Value)],
            [.. facts.OrderByDescending(f => f.Value)],
            .. Enumerable.Range(0, 20).Select(_ => facts.OrderBy(_ => shuffler.Next()).ToArray()),
        ];
        foreach (var order in orders)
        {
            var actual = FinancialFactSeriesShaper.SelectAnnual(order, Priority);
            actual.Winner.Should().BeSameAs(expected.Winner);
            actual.EquallyRanked.Should().Equal(expected.EquallyRanked);
            actual.TiedBeforeAccession.Should().Equal(expected.TiedBeforeAccession);
            actual.ConflictingValues.Should().Equal(expected.ConflictingValues);
        }
        return expected;
    }

    // A bank's annual report states its top line under several revenue tags and repeats two earlier
    // years under its own fiscal identity; a later proxy repeats the preferred tag rounded.
    [Fact]
    public void SelectAnnual_BankWithSeveralRevenueConcepts_PicksThePreferredConceptOfTheLatestYear()
    {
        var revenues = Year(28_656m);

        var selection = SelectInEveryOrder(
            Year(27_335m, start: new(2024, 1, 1), end: new(2024, 12, 31)),
            Year(28_013m, start: new(2023, 1, 1), end: new(2023, 12, 31)),
            Year(28_540m, Second),
            revenues,
            Year(11_891m, Third),
            Year(
                28_700m,
                accession: "0000000001-26-000040",
                form: DocumentType.Def14A,
                filed: new(2026, 3, 10)
            )
        );

        selection.Winner.Should().BeSameAs(revenues);
        selection.IsWithheld.Should().BeFalse();
        selection.EquallyRanked.Should().Equal(revenues);
        selection.TiedBeforeAccession.Should().Equal(revenues);
    }

    [Fact]
    public void SelectAnnual_AmendedAnnualReport_PicksTheAmendmentOverALaterQuarterlyRepeat()
    {
        var amended = Year(
            9_101m,
            accession: Amendment,
            form: DocumentType.TenKa,
            filed: new(2026, 4, 2)
        );

        var selection = SelectInEveryOrder(
            Year(9_140m),
            amended,
            Year(
                1_831m,
                accession: "0000000001-26-000044",
                form: DocumentType.TenQ,
                filed: new(2026, 4, 23)
            )
        );

        selection.Winner.Should().BeSameAs(amended);
    }

    // One report states net income for the year twice, under windows that start a few days apart.
    [Fact]
    public void SelectAnnual_EquallyRankedNetIncomesDisagree_WithholdsTheYearAndReportsBoth()
    {
        var calendar = Year(412m);
        var fiscal = Year(398m, start: new(2024, 12, 29));

        var selection = SelectInEveryOrder(
            calendar,
            fiscal,
            Year(390m, Second),
            Year(405m, accession: "0000000001-26-000009", filed: new(2026, 1, 30))
        );

        selection.Winner.Should().BeNull();
        selection.IsWithheld.Should().BeTrue();
        selection.ConflictingValues.Should().Equal((398m, "USD"), (412m, "USD"));
        selection.EquallyRanked.Should().Equal(fiscal, calendar);
    }

    [Fact]
    public void SelectAnnual_EquallyRankedFactsInTwoCurrencies_WithholdsTheYear()
    {
        var selection = SelectInEveryOrder(Year(412m, unit: "USD"), Year(412m, unit: "EUR"));

        selection.Winner.Should().BeNull();
        selection.ConflictingValues.Should().Equal((412m, "EUR"), (412m, "USD"));
    }

    // The conflict sits below the winner, so it decides nothing.
    [Fact]
    public void SelectAnnual_LowerRankedFactsDisagree_KeepsTheWinner()
    {
        var winner = Year(412m);

        var selection = SelectInEveryOrder(winner, Year(390m, Second), Year(391m, SecondTwin));

        selection.Winner.Should().BeSameAs(winner);
        selection.IsWithheld.Should().BeFalse();
    }

    [Fact]
    public void SelectAnnual_EquivalentDuplicates_CollapseToOneWinner()
    {
        var one = Year(412.0m, Second);
        var other = Year(412m, SecondTwin);
        var otherWindow = Year(412m, Second, start: new(2024, 12, 29));

        var selection = SelectInEveryOrder(one, other, otherWindow);

        selection.IsWithheld.Should().BeFalse();
        selection.Winner.Should().BeSameAs(otherWindow);
        selection.EquallyRanked.Should().BeEquivalentTo([one, other, otherWindow]);
    }

    // Two reports filed the same day state the year in two currencies: accession picks a winner, and
    // the tie it broke stays readable.
    [Fact]
    public void SelectAnnual_SameDayFilings_ReturnsEveryFactTiedBeforeAccession()
    {
        var first = Year(412m, unit: "EUR");
        var firstDuplicate = Year(412m, unit: "EUR", start: new(2024, 12, 29));
        var second = Year(455m, accession: Amendment, form: DocumentType.TenKa);

        var selection = SelectInEveryOrder(
            first,
            firstDuplicate,
            second,
            Year(500m, Second, accession: Amendment),
            Year(400m, accession: "0000000001-26-000001", filed: new(2026, 1, 30))
        );

        selection.Winner.Should().BeSameAs(second);
        selection.EquallyRanked.Should().Equal(second);
        selection.TiedBeforeAccession.Should().Equal(second, firstDuplicate, first);
    }

    // A linguistic comparison puts "B" after "a"; an ordinal one does not.
    [Fact]
    public void SelectAnnual_AccessionsDifferInCase_ComparesThemOrdinally()
    {
        var lower = Year(412m, accession: "report-a");

        var selection = SelectInEveryOrder(lower, Year(455m, accession: "report-B"));

        selection.Winner.Should().BeSameAs(lower);
    }

    [Fact]
    public void SelectAnnual_OnlyPartYearsUnderTheYear_SelectsNothingAndWithholdsNothing()
    {
        var point = Year(1m, start: YearEnd);
        point.PeriodType = FactPeriodType.Instant;

        var selection = SelectInEveryOrder(
            Year(100m, start: new(2025, 10, 1)),
            Year(300m, end: new(2025, 9, 30)),
            point
        );

        selection.Winner.Should().BeNull();
        selection.IsWithheld.Should().BeFalse();
        selection.TiedBeforeAccession.Should().BeEmpty();
    }

    // Projected copies can carry no id, so the source they name must order them.
    [Fact]
    public void SelectAnnual_DuplicatesWithEmptyIds_OrdersThemByForm()
    {
        var original = Year(412m);
        var amendment = Year(412m, form: DocumentType.TenKa);
        original.Id = amendment.Id = Guid.Empty;

        var selection = SelectInEveryOrder(amendment, original);

        selection.IsWithheld.Should().BeFalse();
        selection.Winner.Form.Should().Be(DocumentType.TenK);
        selection.EquallyRanked.Should().Equal(original, amendment);
    }

    [Fact]
    public void SelectAnnual_DuplicatesWithEmptyIds_OrdersThemByDocument()
    {
        var first = Year(412m);
        var second = Year(412m);
        first.Id = second.Id = Guid.Empty;
        first.DocumentId = new Guid("00000000-0000-0000-0000-000000000001");
        second.DocumentId = new Guid("00000000-0000-0000-0000-000000000002");

        var selection = SelectInEveryOrder(second, first);

        selection.Winner.DocumentId.Should().Be(first.DocumentId);
        selection.EquallyRanked.Should().Equal(first, second);
    }

    [Fact]
    public void SelectAnnual_MissingAccessionsSpeltTwoWaysDisagree_WithholdsTheYear()
    {
        var selection = SelectInEveryOrder(Year(412m, accession: null), Year(398m, accession: ""));

        selection.Winner.Should().BeNull();
        selection.EquallyRanked.Should().HaveCount(2);
        selection.ConflictingValues.Should().Equal((398m, "USD"), (412m, "USD"));
    }

    [Fact]
    public void SelectAnnual_AnnualSpanLabelledAsAQuarter_SelectsNothing()
    {
        var quarter = Year(412m);
        quarter.FiscalPeriod = SecFiscalPeriod.Q4;

        SelectInEveryOrder(quarter).TiedBeforeAccession.Should().BeEmpty();
    }

    [Fact]
    public void SelectAnnual_AnnualSpanTypedAsAnInstant_SelectsNothing()
    {
        var instant = Year(412m);
        instant.PeriodType = FactPeriodType.Instant;

        SelectInEveryOrder(instant).TiedBeforeAccession.Should().BeEmpty();
    }

    [Theory]
    [InlineData(FiscalPeriodSpanDays.MinAnnual - 1, false)]
    [InlineData(FiscalPeriodSpanDays.MinAnnual, true)]
    [InlineData(FiscalPeriodSpanDays.MaxAnnual, true)]
    [InlineData(FiscalPeriodSpanDays.MaxAnnual + 1, false)]
    public void SelectAnnual_SpanAtTheAnnualBounds_AdmitsOnlyTheInclusiveRange(
        int spanDays,
        bool admitted
    )
    {
        var fact = Year(412m, start: YearEnd.AddDays(-spanDays));

        var selection = SelectInEveryOrder(fact);

        selection.Winner.Should().BeSameAs(admitted ? fact : null);
    }
}
