using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>What proves that a bank's revenue tag filed at zero states no revenue.</summary>
public class BankFiledZerosTests
{
    private const string Quarter =
        "0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1";

    // The zero is judged by one filing's lines for its exact dates, and by nothing else.
    [Theory]
    [InlineData("REV=0", true)]
    [InlineData("ESTATE=0", true)]
    [InlineData("FEE=0", true)]
    [InlineData("REV=1", false)]
    public void AZeroBesideAPositiveSum_IsNoRevenue_WhateverItsTag(string tagged, bool withheld)
    {
        Judge($"{Quarter} NII=300 NONII=100 {tagged}").Should().Be(withheld);
    }

    [Theory]
    // Signed as filed, one line may be a loss as long as the sum is not.
    [InlineData("NII=300 NONII=-100", true)]
    [InlineData("NII=-50 NONII=100", true)]
    [InlineData("NII=300 NONII=-300", false)]
    [InlineData("NII=300 NONII=-350", false)]
    [InlineData("NII=300", false)]
    [InlineData("NONII=100", false)]
    [InlineData("NII=300 NONII=100 NONII=90", false)]
    [InlineData("NII=300 NII=310 NONII=100", false)]
    // 350 less 50 of interest expense is 280 after the provision of 20, so the tag holds gross interest.
    [InlineData("NII=350 IE=50 AFTER=280 PROV=20 NONII=100", false)]
    [InlineData("NII=300 IE=50 AFTER=280 PROV=20 NONII=100", true)]
    public void AZero_StandsWithoutOnePositiveSumOfItsOwnLines(string lines, bool withheld)
    {
        Judge($"{Quarter} {lines} REV=0").Should().Be(withheld);
    }

    [Theory]
    [InlineData("0000000001-21-000002 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1")]
    [InlineData("0000000001-21-000001 10-Q/A 2021-05-05 2021-01-01 2021-03-31 2021 Q1")]
    [InlineData("0000000001-21-000001 10-Q 2021-05-06 2021-01-01 2021-03-31 2021 Q1")]
    [InlineData("0000000001-21-000001 10-Q 2021-05-05 2020-12-31 2021-03-31 2021 Q1")]
    [InlineData("0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-04-01 2021 Q1")]
    public void AZero_IsNeverJudgedByAnotherFilingOrPeriod(string zero)
    {
        Judge($"{Quarter} NII=300 NONII=100\n{zero} REV=0").Should().BeFalse();
    }

    [Theory]
    [InlineData("a document of its own", false)]
    [InlineData("two documents of the lines", false)]
    [InlineData("a document beside lines without one", true)]
    [InlineData("another currency", false)]
    [InlineData("another source", false)]
    [InlineData("another issuer", false)]
    [InlineData("a segment", false)]
    [InlineData("a period after the filing", false)]
    public void AZero_NeedsItsLinesOnOneBasis(string difference, bool withheld)
    {
        var document = Guid.NewGuid();
        Judge(
                $"{Quarter} NII=300 NONII=100 REV=0",
                (tag, fact) =>
                {
                    var isZero = tag == "Revenues";
                    if (difference == "a period after the filing")
                        fact.PeriodEnd = fact.FiledDate.AddDays(1);
                    if (difference == "two documents of the lines")
                        fact.DocumentId = tag == "NoninterestIncome" ? Guid.NewGuid() : document;
                    if (difference == "a document of its own")
                        fact.DocumentId = isZero ? Guid.NewGuid() : document;
                    if (!isZero)
                        return;
                    if (difference == "a document beside lines without one")
                        fact.DocumentId = document;
                    if (difference == "another currency")
                        fact.Unit = "EUR";
                    if (difference == "another source")
                        fact.Source = FinancialFactSource.ReportedStatement;
                    if (difference == "another issuer")
                        fact.EquityIssuerId = Guid.NewGuid();
                    if (difference == "a segment")
                        fact.DimensionsKey = "segment";
                }
            )
            .Should()
            .Be(withheld);
    }

    private static bool Judge(string rows, Action<string, FinancialFact> change = null)
    {
        var issuer = Guid.NewGuid();
        var concepts = new Dictionary<string, Guid>();
        var facts = RecordedBankQuarters.Read(rows);
        foreach (var (tag, fact) in facts)
        {
            fact.EquityIssuerId = issuer;
            concepts.TryAdd(tag, Guid.NewGuid());
            fact.FinancialConceptId = concepts[tag];
            fact.DimensionsKey = "";
            change?.Invoke(tag, fact);
        }
        string[] revenue =
        [
            "Revenues",
            "RealEstateRevenueNet",
            "RevenueFromContractWithCustomerExcludingAssessedTax",
        ];
        return BankSumProof
            .Of(facts.Where(f => !revenue.Contains(f.Tag)))
            .WithholdsFiledZero(facts.Single(f => revenue.Contains(f.Tag)).Fact);
    }
}
