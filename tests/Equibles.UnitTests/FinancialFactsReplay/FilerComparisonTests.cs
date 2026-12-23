using Equibles.FinancialFactsReplay;
using Equibles.Integrations.Sec.Models.Responses;

namespace Equibles.UnitTests.FinancialFactsReplay;

// The replay gate's decision for one filer: a head that newly serves a figure its balance sheet
// rules out, or refuses the plausible figure served at a line's latest period, is a violation that
// only an acknowledgement naming that exact figure lets through.
public class FilerComparisonTests
{
    private static readonly DateOnly YearEnd = new(2025, 12, 31);
    private const string AnnualReport = "0000000001-26-000001";
    private const string QuarterlyReport = "0000000001-26-000002";

    [Fact]
    public void Compare_HeadKeepsAThousandFoldDebtTheBaseRefused_NewlyServesAWrongFigure()
    {
        var filer = Filer(withQuarterlyDebt: true);
        var misscaled = Index(filer, 30_000_000_000m);

        var outcome = FilerComparison.Compare(
            filer,
            new HashSet<int> { misscaled },
            new HashSet<int>()
        );

        outcome.Counts[FilerComparison.WrongNewlyServed].Should().Be(1);
        outcome.Counts[FilerComparison.NewlyKeptWrong].Should().Be(1);
        var violation = outcome.Violations.Should().ContainSingle().Subject;
        violation.Kind.Should().Be(ViolationKind.NewlyServesWrong);
        violation.Value.Should().Be(30_000_000_000m);
        violation.BaseServed.Should().Be(30_000_000m);
        violation.Concept.Should().Be("us-gaap:LongTermDebtNoncurrent");
    }

    [Fact]
    public void Compare_HeadRefusesThePlausibleFigureOfTheLatestPeriod_RefusesServedLatest()
    {
        var filer = Filer(withQuarterlyDebt: false);
        var debt = Index(filer, 30_000_000m);

        var outcome = FilerComparison.Compare(filer, new HashSet<int>(), new HashSet<int> { debt });

        outcome.Counts[FilerComparison.NewlyRefusedWrong].Should().Be(1);
        outcome.Counts[FilerComparison.WrongRefusalOnServedLatest].Should().Be(1);
        outcome
            .Violations.Should()
            .ContainSingle()
            .Which.Kind.Should()
            .Be(ViolationKind.RefusesServedLatest);
    }

    [Fact]
    public void Compare_SameRefusalsAtBaseAndHead_FindsNothing()
    {
        var filer = Filer(withQuarterlyDebt: true);
        var refused = new HashSet<int> { Index(filer, 30_000_000_000m) };

        var outcome = FilerComparison.Compare(filer, refused, refused);

        outcome.Counts.Should().BeEmpty();
        outcome.Violations.Should().BeEmpty();
    }

    [Fact]
    public void Settle_AnAcknowledgementNamingTheFigure_AcceptsOnlyThatFigure()
    {
        var filer = Filer(withQuarterlyDebt: true);
        var outcome = FilerComparison.Compare(
            filer,
            new HashSet<int> { Index(filer, 30_000_000_000m) },
            new HashSet<int>()
        );
        var named = Acknowledgement(30_000_000_000m);
        var otherValue = Acknowledgement(31_000_000m);

        var accepted = Report(outcome, named);
        var refused = Report(outcome, otherValue);

        accepted.Failed.Should().BeFalse();
        accepted.Acknowledged.Should().ContainSingle();
        refused.Failed.Should().BeTrue();
        refused.Stale.Should().ContainSingle();
    }

    private static ReplayReport Report(FilerOutcome outcome, Acknowledgement acknowledgement)
    {
        var report = new ReplayReport();
        report.Add(outcome);
        report.Settle([acknowledgement]);
        return report;
    }

    private static Acknowledgement Acknowledgement(decimal value) =>
        new()
        {
            Kind = "newly-serves-wrong",
            Cik = 1,
            Concept = "us-gaap:LongTermDebtNoncurrent",
            Unit = "USD",
            PeriodEnd = YearEnd,
            Value = value,
            Reason = "test",
        };

    private static int Index(Filer filer, decimal value) =>
        filer.Facts.FindIndex(f => f.Value == value);

    // A 10-K stating total assets of 100M, liabilities of 60M and long-term debt of 30M at the year
    // end, and optionally a later 10-Q repeating that debt a thousand-fold.
    private static Filer Filer(bool withQuarterlyDebt)
    {
        var debt = new List<CompanyFactValue> { Value(30_000_000m, AnnualReport, "10-K", 2, 15) };
        if (withQuarterlyDebt)
            debt.Add(Value(30_000_000_000m, QuarterlyReport, "10-Q", 5, 10));

        var response = new CompanyFactsResponse
        {
            Cik = 1,
            EntityName = "Test filer",
            Facts = new()
            {
                ["us-gaap"] = new()
                {
                    ["Assets"] = Concept(Value(100_000_000m, AnnualReport, "10-K", 2, 15)),
                    ["Liabilities"] = Concept(Value(60_000_000m, AnnualReport, "10-K", 2, 15)),
                    ["LongTermDebtNoncurrent"] = Concept(debt.ToArray()),
                },
            },
        };
        return CompanyFactsCorpus.Build("CIK0000000001.json", response);
    }

    private static CompanyFactConcept Concept(params CompanyFactValue[] values) =>
        new() { Units = new() { ["USD"] = values.ToList() } };

    private static CompanyFactValue Value(
        decimal value,
        string accession,
        string form,
        int filedMonth,
        int filedDay
    ) =>
        new()
        {
            End = YearEnd,
            Val = value,
            Accn = accession,
            Form = form,
            Filed = new DateOnly(2026, filedMonth, filedDay),
        };
}
