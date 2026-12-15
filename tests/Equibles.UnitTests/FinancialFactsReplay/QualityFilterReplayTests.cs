using Equibles.FinancialFactsReplay;
using Equibles.Integrations.Sec.Models.Responses;

namespace Equibles.UnitTests.FinancialFactsReplay;

// The replay finds the import's judgement by name: a renamed or bypassed step must fail here, not measure the filter
// alone without saying so.
public class QualityFilterReplayTests
{
    private static readonly DateOnly YearEnd = new(2025, 12, 31);

    [Fact]
    public void Rejected_DebtOnlyTheBalanceSheetEvaluatorRefuses_IsReported()
    {
        (string Tag, decimal Value)[] totals =
        [
            ("Assets", 25_000_000m),
            ("Liabilities", 7_000_000m),
            ("StockholdersEquity", 18_000_000m),
        ];
        var filer = CompanyFactsCorpus.Build(
            "CIK0000000001.json",
            new CompanyFactsResponse
            {
                Cik = 1,
                EntityName = "Example",
                Facts = new()
                {
                    ["us-gaap"] = new[] { (Tag: "LongTermDebt", Value: 40_000_000m) }
                        .Concat(totals)
                        .ToDictionary(
                            figure => figure.Tag,
                            figure => new CompanyFactConcept
                            {
                                Units = new()
                                {
                                    ["USD"] =
                                    [
                                        Value("0000000001-26-000001", "10-K", 60, figure.Value),
                                        Value("0000000001-26-000002", "10-Q", 130, figure.Value),
                                    ],
                                },
                            }
                        ),
                },
            }
        );

        var rejected = QualityFilterReplay.Rejected(filer);

        rejected
            .Select(index => filer.Facts[index].Value)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(value => value == 40_000_000m);
    }

    private static CompanyFactValue Value(
        string accession,
        string form,
        int filedAfter,
        decimal value
    ) =>
        new()
        {
            End = YearEnd,
            Val = value,
            Accn = accession,
            Fy = YearEnd.Year,
            Fp = "FY",
            Form = form,
            Filed = YearEnd.AddDays(filedAfter),
        };
}
