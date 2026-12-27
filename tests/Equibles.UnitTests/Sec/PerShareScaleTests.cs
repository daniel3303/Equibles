using System.Globalization;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// European reports that file a per-share figure a thousand times too large, by a scale (LU-VE's FY2025 report) or by a
/// format that reads its decimal separator as grouping (Revenio's FY2022 report). How it was filed only raises the
/// question; a second fact answers it.
/// </summary>
public class PerShareScaleTests
{
    private const string Lei = "549300JUGBT2EH17X827";
    private static readonly DateOnly Filed = new(2026, 3, 31);
    private static readonly DateOnly OtherFiled = new(2025, 3, 31);

    [Fact]
    public void Parse_InlineFact_KeepsTheScaleAndFormatItWasFiledWith()
    {
        var facts = Parse(
            new EsefPerShareReport()
                .PerShare(EsefPerShareReport.BasicEps, 2025, "2,29", scale: 3)
                .PerShare(EsefPerShareReport.DilutedEps, 2025, "2,27")
        );

        var basic = facts.Single(f => f.Tag == EsefPerShareReport.BasicEps);
        basic.Value.Should().Be(2290m);
        basic.FiledScale.Should().Be(3);
        basic.FiledFormat.Should().Be("num-comma-decimal");
        basic.FiledFormatIsRegistered.Should().BeTrue();
        facts.Single(f => f.Tag == EsefPerShareReport.DilutedEps).FiledScale.Should().BeNull();
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(6, true)]
    [InlineData(null, false)]
    [InlineData(0, false)]
    [InlineData(-2, false)]
    // Pence and cents produce hundreds on correct figures.
    [InlineData(2, false)]
    public void Fault_OnlyAScaleOfThousandsOrMillions(int? scale, bool expected)
    {
        var fact = Parse(
                new EsefPerShareReport().PerShare(EsefPerShareReport.BasicEps, 2025, "2,29", scale)
            )
            .Single();

        PerShareScale.Fault(fact).Should().Be(expected ? PerShareScaleFault.FiledScale : null);
    }

    // Filers put a negative precision on correct per-share figures too: 13.91 filed with decimals of -2 stays.
    [Fact]
    public void Fault_NegativePrecisionWithoutAScale_IsNone()
    {
        var fact = Parse(
                new EsefPerShareReport().PerShare(
                    EsefPerShareReport.BasicEps,
                    2025,
                    "13,91",
                    decimals: -2
                )
            )
            .Single();

        PerShareScale.Fault(fact).Should().BeNull();
    }

    [Fact]
    public void Fault_AmountThatIsNotPerShare_IsNone()
    {
        var facts = Parse(
            new EsefPerShareReport().Money(EsefPerShareReport.OwnersProfit, 2025, "141.316", 3)
        );

        facts.Should().OnlyContain(fact => PerShareScale.Fault(fact) == null);
    }

    [Theory]
    // 2,290 per share times 61.7 million shares is a thousand times the profit of 141 million.
    [InlineData("141.316", 3, "WeightedAverageShares", PerShareScaleProduct.RefutesScale)]
    [InlineData("-141.316", 3, "WeightedAverageShares", PerShareScaleProduct.Silent)]
    // The profit is the thousand-fold wrong one here, so nothing is said about the figure's scale.
    [InlineData("141.316", 0, "WeightedAverageShares", PerShareScaleProduct.Silent)]
    [InlineData("141.316", 6, "WeightedAverageShares", PerShareScaleProduct.ConfirmsFigure)]
    [InlineData("141.316", 3, "NumberOfSharesIssued", PerShareScaleProduct.Silent)]
    [InlineData("141.316", 3, "NumberOfSharesOutstanding", PerShareScaleProduct.Silent)]
    public void OwnProduct_ProfitAndShareCount(
        string profit,
        int profitScale,
        string shareTag,
        PerShareScaleProduct expected
    )
    {
        var facts = Parse(
            new EsefPerShareReport()
                .PerShare(EsefPerShareReport.BasicEps, 2025, "2,29", scale: 3)
                .Money(EsefPerShareReport.OwnersProfit, 2025, profit, profitScale)
                .Shares(shareTag, 2025, "61.685.000")
        );

        var product = PerShareScale.OwnProduct(
            facts.Single(f => f.Tag == EsefPerShareReport.BasicEps),
            facts
        );

        product.Should().Be(expected);
    }

    [Fact]
    public void Judge_OtherFilingStatesTheFigure_CorrectsItAndTheSameLineOfTheOtherYear()
    {
        var (current, prior, diluted) = (
            Candidate(2290m, 2025),
            Candidate(1470m, 2024, witnesses: Witness(1.47m)),
            Candidate(2270m, 2025, EsefPerShareReport.DilutedEps)
        );

        var verdicts = PerShareScale.Judge([current, prior, diluted], []);

        verdicts
            .Select(verdict => (verdict.Proof, verdict.IsCorrected, verdict.Corrected))
            .Should()
            .Equal(
                (PerShareScaleProof.SameLine, true, 2.29m),
                (PerShareScaleProof.OtherFiling, true, 1.47m),
                (PerShareScaleProof.None, false, 2270m)
            );
    }

    [Fact]
    public void Judge_LineProvenForAnotherScale_ProvesNothing()
    {
        var verdicts = PerShareScale.Judge(
            [
                Candidate(2_290_000m, 2025, scale: 6),
                Candidate(1470m, 2024, witnesses: Witness(1.47m)),
            ],
            []
        );

        verdicts[0].Proof.Should().Be(PerShareScaleProof.None);
    }

    [Theory]
    [InlineData("1.47", true)]
    // Rounded to the coarser of the two.
    [InlineData("1.5", true)]
    [InlineData("-1.47", false)]
    [InlineData("1.52", false)]
    [InlineData("1470", false)]
    [InlineData("0", false)]
    public void Judge_OtherFiling_ProvesOnlyTheSameFigure(string other, bool proven)
    {
        var witness = Witness(decimal.Parse(other, CultureInfo.InvariantCulture));

        var verdict = PerShareScale.Judge([Candidate(1470.00m, 2024, witnesses: witness)], []);

        verdict.Single().IsCorrected.Should().Be(proven);
    }

    // DIA consolidated its shares a thousand to one on 5 February 2025, before the filing of 28 February that still
    // states 2024 on the old basis; the next report's figure is a thousand times larger, and right.
    [Theory]
    [InlineData("2025-02-05", false)]
    [InlineData("2025-06-30", false)]
    [InlineData("2024-06-30", true)]
    [InlineData("2026-06-30", true)]
    public void Judge_StoredSplitBetweenThePeriodAndTheLaterFiling_VoidsTheOtherFiling(
        string split,
        bool proven
    )
    {
        var verdict = PerShareScale.Judge(
            [Candidate(1470m, 2024, witnesses: Witness(1.47m))],
            [DateOnly.Parse(split, CultureInfo.InvariantCulture)]
        );

        verdict.Single().IsCorrected.Should().Be(proven);
    }

    [Theory]
    [InlineData(58_000_000L, 58_000_000_000L, false)]
    [InlineData(58_000_000L, 58_000_000L, true)]
    [InlineData(58_000_000L, null, true)]
    public void Judge_WeightedCountsApartByTheSameFactor_VoidsTheOtherFiling(
        long candidateShares,
        long? witnessShares,
        bool proven
    )
    {
        var witness = Witness(1.47m) with { WeightedShares = witnessShares };

        var verdict = PerShareScale.Judge(
            [Candidate(1470m, 2024, witnesses: witness) with { WeightedShares = candidateShares }],
            []
        );

        verdict.Single().IsCorrected.Should().Be(proven);
    }

    // The larger figure of a consolidated company states no scale, so it never reaches the proofs.
    [Theory]
    [InlineData("1470", null)]
    [InlineData("1.470,00", null)]
    [InlineData("1.470", PerShareScaleFault.GroupAfterDigits)]
    [InlineData("0.818", PerShareScaleFault.GroupAfterZero)]
    [InlineData("1.470.000", null)]
    public void Fault_FigureFiledWithoutAScale_OnlyALoneGroupIsInDoubt(
        string text,
        PerShareScaleFault? expected
    )
    {
        var fact = Parse(new EsefPerShareReport().PerShare(EsefPerShareReport.BasicEps, 2024, text))
            .Single();

        PerShareScale.Fault(fact).Should().Be(expected);
    }

    // Samsung's EPS of 3,841 won is right and no second fact says so: only a contradiction withholds such a figure.
    [Theory]
    [InlineData(
        PerShareScaleFault.GroupAfterDigits,
        PerShareScaleProduct.Silent,
        PerShareScaleProof.LeftAsFiled
    )]
    [InlineData(
        PerShareScaleFault.GroupAfterDigits,
        PerShareScaleProduct.RefutesScale,
        PerShareScaleProof.None
    )]
    [InlineData(
        PerShareScaleFault.GroupAfterZero,
        PerShareScaleProduct.Silent,
        PerShareScaleProof.None
    )]
    [InlineData(
        PerShareScaleFault.GroupAfterZero,
        PerShareScaleProduct.RefutesScale,
        PerShareScaleProof.None
    )]
    [InlineData(
        PerShareScaleFault.GroupAfterZero,
        PerShareScaleProduct.ConfirmsFigure,
        PerShareScaleProof.LeftAsFiled
    )]
    public void Judge_LoneGroupWithoutAnotherFiling_NeverCorrectsIt(
        PerShareScaleFault fault,
        PerShareScaleProduct product,
        PerShareScaleProof expected
    )
    {
        var candidate = Candidate(3841m, 2025) with { Fault = fault, Product = product };

        PerShareScale.Judge([candidate], []).Single().Proof.Should().Be(expected);
    }

    [Fact]
    public void Judge_LoneGroupProvenForOneYear_CorrectsTheSameLineOfTheOther()
    {
        var current = Candidate(1.018m * 1000, 2025) with
        {
            Fault = PerShareScaleFault.GroupAfterDigits,
        };
        var prior = Candidate(818m, 2024, witnesses: Witness(0.818m)) with
        {
            Fault = PerShareScaleFault.GroupAfterZero,
        };

        PerShareScale
            .Judge([current, prior], [])
            .Select(verdict => verdict.Corrected)
            .Should()
            .Equal(1.018m, 0.818m);
    }

    // Hydratec's FY2025 report prints its count in full and files it with a scale of 3; others print thousands and
    // file none. Either would make a right figure look a thousand times off, or a wrong one look right.
    [Theory]
    [InlineData("61.685.000", null, PerShareScaleProduct.RefutesScale)]
    [InlineData("61.685", 3, PerShareScaleProduct.RefutesScale)]
    [InlineData("1.299.078", 3, PerShareScaleProduct.Silent)]
    [InlineData("61.685", null, PerShareScaleProduct.Silent)]
    public void OwnProduct_CountWhoseDigitsAndScaleDisagree_IsNoEvidence(
        string shares,
        int? scale,
        PerShareScaleProduct expected
    )
    {
        // Each profit is the count times 2.29 per share.
        var profit = shares == "1.299.078" ? "2.974.889" : "141.259";
        var facts = Parse(
            new EsefPerShareReport()
                .PerShare(EsefPerShareReport.BasicEps, 2025, "2,29", scale: 3)
                .Money(EsefPerShareReport.OwnersProfit, 2025, profit, shares == "1.299.078" ? 0 : 3)
                .Shares(EsefPerShareReport.WeightedShares, 2025, shares, scale)
        );

        PerShareScale
            .OwnProduct(facts.Single(f => f.Tag == EsefPerShareReport.BasicEps), facts)
            .Should()
            .Be(expected);
    }

    [Theory]
    [InlineData(PerShareScaleProduct.RefutesScale, PerShareScaleProof.OwnProduct)]
    [InlineData(PerShareScaleProduct.ConfirmsFigure, PerShareScaleProof.LeftAsFiled)]
    [InlineData(PerShareScaleProduct.Silent, PerShareScaleProof.None)]
    public void Judge_NoOtherFiling_FollowsTheFilingsOwnProduct(
        PerShareScaleProduct product,
        PerShareScaleProof expected
    )
    {
        var verdict = PerShareScale.Judge([Candidate(2290m, 2025) with { Product = product }], []);

        verdict.Single().Proof.Should().Be(expected);
    }

    // One proof says the figure is wrong and another that it is right: neither is acted on.
    [Theory]
    [InlineData(PerShareScaleFault.FiledScale, PerShareScaleProof.None)]
    [InlineData(PerShareScaleFault.GroupAfterDigits, PerShareScaleProof.LeftAsFiled)]
    [InlineData(PerShareScaleFault.GroupAfterZero, PerShareScaleProof.LeftAsFiled)]
    public void Judge_OtherFilingAgainstTheOwnProduct_CorrectsNothing(
        PerShareScaleFault fault,
        PerShareScaleProof expected
    )
    {
        var conflicted = Candidate(1470m, 2024, witnesses: Witness(1.47m)) with
        {
            Fault = fault,
            Product = PerShareScaleProduct.ConfirmsFigure,
        };
        var sibling = Candidate(2290m, 2025);

        var verdicts = PerShareScale.Judge([conflicted, sibling], []);

        verdicts[0].Proof.Should().Be(expected);
        verdicts[1].Proof.Should().Be(PerShareScaleProof.None);
    }

    // INPRO's FY2021 report files an EPS of 1.0148 with a scale of 3 and a precision of 1. The places agree by chance:
    // printed in thousands, it would be an EPS of 1,014.8.
    [Fact]
    public void Fault_PlacesThatAgreeOnAFigurePrintedInFull_IsTheScale()
    {
        var fact = Parse(
                new EsefPerShareReport().PerShare(
                    EsefPerShareReport.DilutedEps,
                    2021,
                    "1,0148",
                    scale: 3,
                    decimals: 1
                )
            )
            .Single();

        PerShareScale.Fault(fact).Should().Be(PerShareScaleFault.FiledScale);
    }

    // Maurel et Prom's FY2024 and GVS's FY2021 reports print their EPS in thousands, five places for a precision of two.
    [Theory]
    [InlineData("0,00106", 3, 2, "1.06")]
    [InlineData("0,00057", 3, 2, "0.57")]
    public void Fault_FigurePrintedInTheScaleItIsFiledWith_IsNone(
        string text,
        int scale,
        int decimals,
        string value
    )
    {
        var fact = Parse(
                new EsefPerShareReport().PerShare(
                    EsefPerShareReport.BasicEps,
                    2024,
                    text,
                    scale,
                    decimals
                )
            )
            .Single();

        fact.Value.Should().Be(decimal.Parse(value, CultureInfo.InvariantCulture));
        PerShareScale.Fault(fact).Should().BeNull();
    }

    [Theory]
    [InlineData("1.17", PerShareScaleCopy.OtherReport, true)]
    // Neither the same report again nor digits software wrote out say how the figure was printed.
    [InlineData("1.17", PerShareScaleCopy.SameReport, false)]
    [InlineData("1.17", PerShareScaleCopy.Json, false)]
    // Digits that end in three zeros can be another scaled figure, and a whole number a lost separator.
    [InlineData("1.17000", PerShareScaleCopy.OtherReport, false)]
    [InlineData("1", PerShareScaleCopy.OtherReport, false)]
    public void Judge_OtherReportStatesTheFiledValueInDigits_LeavesItAsFiled(
        string other,
        PerShareScaleCopy copy,
        bool confirmed
    )
    {
        var witness = Witness(decimal.Parse(other, CultureInfo.InvariantCulture)) with
        {
            Copy = copy,
        };

        PerShareScale
            .Judge([Candidate(1.17000m, 2024, witnesses: witness)], [])
            .Single()
            .Proof.Should()
            .Be(confirmed ? PerShareScaleProof.LeftAsFiled : PerShareScaleProof.None);
    }

    // The unit decides, not a list of names.
    [Theory]
    [InlineData("BasicEarningsLossPerShareFromDiscontinuedOperations")]
    [InlineData(
        "DividendsProposedOrDeclaredBeforeFinancialStatementsAuthorisedForIssueButNotRecognisedAsDistributionToOwnersPerShare"
    )]
    [InlineData("DividendsPaidOrdinarySharesPerShare")]
    [InlineData("ParValuePerShare")]
    public void Fault_AnyLineInMoneyPerShare_IsInDoubtWithAScale(string tag)
    {
        var fact = Parse(new EsefPerShareReport().PerShare(tag, 2025, "0,85", scale: 6)).Single();

        PerShareScale.Fault(fact).Should().Be(PerShareScaleFault.FiledScale);
        PerShareScale.OwnProduct(fact, [fact]).Should().Be(PerShareScaleProduct.Silent);
    }

    // Boreo's FY2021 report tags an EPS of 1,99 in plain euros at a scale of 6. A dividend so tagged can be the whole
    // amount paid: Globe Trade Centre's 132.1 million zloty.
    [Theory]
    [InlineData(EsefPerShareReport.BasicEps, true)]
    [InlineData("DividendsRecognisedAsDistributionsToOwnersPerShare", false)]
    public void Fault_LineTaggedInPlainMoney_IsInDoubtOnlyForEarnings(string tag, bool expected)
    {
        var fact = new ParsedXbrlFact
        {
            Taxonomy = "ifrs-full",
            Tag = tag,
            Unit = "EUR",
            Value = 1_990_000m,
            FiledScale = 6,
            Decimals = 2,
        };

        PerShareScale.Fault(fact).Should().Be(expected ? PerShareScaleFault.FiledScale : null);
    }

    [Theory]
    [InlineData("EUR/shares", true)]
    [InlineData("EUR", false)]
    [InlineData("shares", false)]
    [InlineData("pure/shares", false)]
    [InlineData("eur/shares", false)]
    [InlineData(null, false)]
    public void IsMoneyPerShare_OnlyACurrencyOverShares(string unit, bool expected) =>
        PerShareScale.IsMoneyPerShare(unit).Should().Be(expected);

    [Theory]
    [InlineData("6560000", "6.56", 6)]
    [InlineData("7143.0", "7.14", 3)]
    [InlineData("7143.0", "7.18", null)]
    [InlineData("6.56", "6.56", null)]
    // One digit against another is too good a chance match at a thousand, not at a million.
    [InlineData("300", "0.3", null)]
    [InlineData("4000", "4.0", null)]
    [InlineData("1000000", "1", 6)]
    // The other report prints thousands and leaves its scale out: the JSON figure is the right one.
    [InlineData("1.17", "0.00117", null)]
    public void ScaleOverOtherFilings_JsonFigure(string value, string other, int? expected) =>
        PerShareScale
            .ScaleOverOtherFilings(
                decimal.Parse(value, CultureInfo.InvariantCulture),
                [Witness(decimal.Parse(other, CultureInfo.InvariantCulture))]
            )
            .Should()
            .Be(expected);

    [Theory]
    [InlineData(6, null, null, PerShareScaleProof.OtherFiling)]
    [InlineData(3, 200_000_000L, 201_000_000L, PerShareScaleProof.OtherFiling)]
    [InlineData(3, 200_000_000L, null, PerShareScaleProof.None)]
    [InlineData(3, null, null, PerShareScaleProof.None)]
    // A consolidation of a thousand to one, which the counts show.
    [InlineData(3, 200_000L, 200_000_000L, PerShareScaleProof.None)]
    public void Judge_JsonFigureAgainstAnotherFiling(
        int scale,
        long? shares,
        long? otherShares,
        PerShareScaleProof expected
    )
    {
        var value = scale == 6 ? 6_560_000m : 6560m;
        var candidate = Candidate(
            value,
            2024,
            scale: scale,
            witnesses: Witness(6.56m) with
            {
                WeightedShares = otherShares,
            }
        ) with
        {
            Fault = PerShareScaleFault.UnscaledCopy,
            WeightedShares = shares,
        };

        PerShareScale.Judge([candidate], []).Single().Proof.Should().Be(expected);
    }

    [Theory]
    [InlineData("6560.5", PerShareScaleCopy.OtherReport, PerShareScaleProof.LeftAsFiled)]
    // The inline copy of the same report states the very value, so it is as filed there too.
    [InlineData("6560", PerShareScaleCopy.SameReport, PerShareScaleProof.LeftAsFiled)]
    [InlineData("6560", PerShareScaleCopy.OtherReport, PerShareScaleProof.None)]
    [InlineData("6560.5", PerShareScaleCopy.Json, PerShareScaleProof.None)]
    public void Judge_JsonFigureAnotherReportAlsoStates_LeavesItAsFiled(
        string other,
        PerShareScaleCopy copy,
        PerShareScaleProof expected
    )
    {
        var value = decimal.Parse(other, CultureInfo.InvariantCulture);
        var candidate = Candidate(
            value,
            2024,
            witnesses: [Witness(6.56m), Witness(value) with { Copy = copy }]
        ) with
        {
            Fault = PerShareScaleFault.UnscaledCopy,
        };

        PerShareScale.Judge([candidate], []).Single().Proof.Should().Be(expected);
    }

    [Fact]
    public void Judge_JsonFigureTheOwnProductOrASplitExplains_LeavesItAsFiled()
    {
        var candidate = Candidate(6560m, 2024, witnesses: Witness(6.56m)) with
        {
            Fault = PerShareScaleFault.UnscaledCopy,
        };

        PerShareScale
            .Judge([candidate with { Product = PerShareScaleProduct.ConfirmsFigure }], [])
            .Single()
            .Proof.Should()
            .Be(PerShareScaleProof.LeftAsFiled);
        PerShareScale
            .Judge([candidate], [new DateOnly(2025, 2, 5)])
            .Single()
            .Proof.Should()
            .Be(PerShareScaleProof.LeftAsFiled);
    }

    [Theory]
    // Both years stand a thousand times too high.
    [InlineData("2290", PerShareScaleFault.UnscaledCopy)]
    // Case of a report whose earlier year is right: 1.757 is no thousandth of a line that stands at 1,986.5.
    [InlineData("1.757", PerShareScaleFault.MinorUnit)]
    [InlineData("-2290", PerShareScaleFault.UnscaledCopy)]
    public void Judge_JsonOneYearContradicted_DoubtsTheYearsOnItsScale(
        string sibling,
        PerShareScaleFault expected
    )
    {
        var contradicted = Copy(1470m, 2024, Witness(1.47m));
        var other = Undoubted(decimal.Parse(sibling, CultureInfo.InvariantCulture), 2025);

        var verdicts = PerShareScale.Judge([contradicted, other], []);

        verdicts[0].Candidate.Should().Be(contradicted);
        verdicts[1].Candidate.Fault.Should().Be(expected);
        verdicts
            .Select(verdict => verdict.Proof)
            .Should()
            .Equal(
                PerShareScaleProof.None,
                expected == PerShareScaleFault.UnscaledCopy
                    ? PerShareScaleProof.None
                    : PerShareScaleProof.LeftAsFiled
            );
    }

    [Fact]
    public void Judge_JsonAnotherLineOrAnExplainedDifference_LeavesTheYearAlone()
    {
        var contradicted = Copy(1470m, 2024, Witness(1.47m));
        var other = Undoubted(2290m, 2025);

        PerShareScale
            .Judge([contradicted, other with { Tag = EsefPerShareReport.DilutedEps }], [])[1]
            .Candidate.Fault.Should()
            .Be(PerShareScaleFault.MinorUnit);
        // A consolidation between the two filings.
        PerShareScale
            .Judge([contradicted, other], [new DateOnly(2025, 2, 5)])[1]
            .Candidate.Fault.Should()
            .Be(PerShareScaleFault.MinorUnit);
        // The own profit and share count agree with the contradicted figure.
        PerShareScale
            .Judge(
                [contradicted with { Product = PerShareScaleProduct.ConfirmsFigure }, other],
                []
            )[1]
            .Candidate.Fault.Should()
            .Be(PerShareScaleFault.MinorUnit);
    }

    [Theory]
    [InlineData(1000, PerShareScaleProof.OwnProduct)]
    [InlineData(1, PerShareScaleProof.LeftAsFiled)]
    [InlineData(null, PerShareScaleProof.None)]
    public void Judge_JsonYearInDoubtWithItsSibling_OwnProductSettlesIt(
        int? ownRatio,
        PerShareScaleProof expected
    )
    {
        var verdicts = PerShareScale.Judge(
            [
                Copy(1470m, 2024, Witness(1.47m)),
                Undoubted(2290m, 2025) with
                {
                    OwnRatio = ownRatio,
                },
            ],
            []
        );

        verdicts[1].Proof.Should().Be(expected);
    }

    // Keep the two filed periods and currency of a recorded JSON line. Change its digits in memory
    // to exercise a second filing on a different share basis or in a different unit.
    private static PerShareScaleCandidate[] JsonLine(string earlier)
    {
        var json = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Esef",
                "maurel-prom-2024-per-share-excerpt.json"
            )
        );
        var line = new JsonXbrlParser()
            .Parse(json.Replace("1.17000", "1470").Replace("1.06000", earlier))
            .Where(fact => fact.Tag == EsefPerShareReport.BasicEps)
            .OrderByDescending(fact => fact.PeriodEnd)
            .ToArray();
        return
        [
            Copy(
                line[0].Value,
                line[0].PeriodEnd.Year,
                Witness(1.47m) with
                {
                    WeightedShares = 58_000_000,
                }
            ) with
            {
                Unit = line[0].Unit,
                WeightedShares = 58_000_000,
            },
            Undoubted(line[1].Value, line[1].PeriodEnd.Year) with
            {
                Unit = line[1].Unit,
            },
        ];
    }

    [Theory]
    [InlineData(true, PerShareScaleProof.LeftAsFiled)]
    [InlineData(false, PerShareScaleProof.None)]
    public void Judge_JsonSiblingOnAnotherShareBasis_NeverDividesIt(
        bool split,
        PerShareScaleProof expected
    )
    {
        var line = JsonLine("6560");
        line[1] = line[1] with
        {
            Fault = PerShareScaleFault.UnscaledCopy,
            Scale = 3,
            WeightedShares = split ? null : 200_000,
            Witnesses = [Witness(6.56m, 2023) with { WeightedShares = 200_000_000 }],
        };
        DateOnly[] splits = split ? [new DateOnly(2024, 2, 5)] : [];

        var verdicts = PerShareScale.Judge(line, splits);

        verdicts[0].Corrected.Should().Be(1.47m);
        verdicts[1].Proof.Should().Be(expected);
        verdicts[1].Corrected.Should().Be(6560m);
    }

    [Fact]
    public void Judge_JsonSiblingInCents_KeepsItsOwnUnitProof()
    {
        var line = JsonLine("6108");
        line[1] = line[1] with
        {
            WeightedShares = 100_000_000,
            OwnRatio = 6108m * 100_000_000 / 6_108_000_000,
            Witnesses = [Witness(61.08m, 2023)],
        };

        var verdicts = PerShareScale.Judge(line, []);

        verdicts[1].Corrected.Should().Be(61.08m);
        verdicts[1].Unit.Should().Be(PerShareUnitProof.OtherFilingAndOwnProduct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Judge_JsonSiblingBetweenTwoScales_RequiresItsOwnProof(bool reverse)
    {
        var line = JsonLine("3120000");
        var million = Copy(2_290_000m, 2025, Witness(2.29m, 2025)) with
        {
            Scale = 6,
            Unit = line[0].Unit,
        };
        PerShareScaleCandidate[] report = reverse
            ? [million, line[0], line[1]]
            : [line[0], million, line[1]];

        var verdicts = PerShareScale.Judge(report, []);

        verdicts[2].Proof.Should().Be(PerShareScaleProof.None);
        verdicts[2].Witness.Should().BeNull();
    }

    [Theory]
    [InlineData(false, PerShareScaleProof.None)]
    [InlineData(true, PerShareScaleProof.LeftAsFiled)]
    public void Judge_JsonSiblingOfSixty_RequiresProofEvenBesideAProvenScale(
        bool confirmed,
        PerShareScaleProof expected
    )
    {
        var line = JsonLine("60");
        line[1] = line[1] with { OwnRatio = confirmed ? 1m : null };

        var verdicts = PerShareScale.Judge(line, []);

        verdicts[0].Corrected.Should().Be(1.47m);
        verdicts[1].Proof.Should().Be(expected);
        verdicts[1].Corrected.Should().Be(60m);
        verdicts[1].Witness.Should().BeNull();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    public void Judge_JsonSharesOnDifferentBases_CannotStartOrSettleDoubt(int scale)
    {
        var difference = scale == 3 ? 1000 : 1_000_000;
        var other = Witness(6.56m) with { WeightedShares = 200_000_000 };
        var source = Copy(6.56m * difference, 2024, other) with
        {
            Scale = scale,
            WeightedShares = 200_000_000m / difference,
            OwnRatio = difference,
        };

        var verdicts = PerShareScale.Judge([source, Undoubted(3_120_000m, 2025)], []);

        verdicts
            .Select(v => v.Proof)
            .Should()
            .Equal(PerShareScaleProof.None, PerShareScaleProof.LeftAsFiled);
    }

    [Theory]
    [InlineData(false, 1000, "3120")]
    [InlineData(true, 1000, "3120")]
    [InlineData(false, 1000000, "3.12")]
    [InlineData(true, 1000000, "3.12")]
    public void Judge_JsonCompetingScales_OnlyTheSiblingsOwnRatioChoosesOne(
        bool reverse,
        int ratio,
        string expected
    )
    {
        var thousand = Copy(1470m, 2024, Witness(1.47m));
        var million = Copy(2_290_000m, 2025, Witness(2.29m, 2025)) with { Scale = 6 };
        var other = Undoubted(3_120_000m, 2023) with { OwnRatio = ratio };

        var verdict = PerShareScale.Judge(
            reverse ? [million, thousand, other] : [thousand, million, other],
            []
        )[2];

        verdict.Proof.Should().Be(PerShareScaleProof.OwnProduct);
        verdict.Corrected.Should().Be(decimal.Parse(expected, CultureInfo.InvariantCulture));
        verdict.Witness.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Judge_TwoDirectJsonProofs_DisagreeInEitherOrder(bool reverse)
    {
        var thousand = Witness(3120m) with { WeightedShares = 1_000_000 };
        var million = Witness(3.12m);
        var candidate = Copy(3_120_000m, 2024) with
        {
            WeightedShares = 1_000_000,
            Witnesses = reverse ? [thousand, million] : [million, thousand],
        };

        var verdict = PerShareScale.Judge([candidate], []).Single();

        verdict.Proof.Should().Be(PerShareScaleProof.None);
        verdict.Witness.Should().BeNull();
    }

    [Fact]
    public void Judge_JsonProductAndDirectProofDisagree_WithholdsTheFigure()
    {
        var candidate = Copy(3_120_000m, 2024, Witness(3.12m)) with
        {
            Scale = 6,
            OwnRatio = 1000m,
        };

        PerShareScale.Judge([candidate], []).Single().Proof.Should().Be(PerShareScaleProof.None);
    }

    [Theory]
    [InlineData(true, false, 1, true)]
    [InlineData(false, false, 1, false)]
    [InlineData(true, true, 1, false)]
    [InlineData(true, false, 100, false)]
    [InlineData(true, false, 1000, false)]
    [InlineData(true, false, 100000, false)]
    public void Judge_JsonScaleAndCents_RequiresIndependentMainUnitOnTheSameBasis(
        bool corroborated,
        bool split,
        int countRatio,
        bool corrected
    )
    {
        var source = Copy(1470m, 2025, Witness(1.47m, 2025));
        var main = Witness(1.146m) with { WeightedShares = 100_000_000m / countRatio };
        var candidate = Undoubted(114_600m, 2024) with
        {
            OwnRatio = 100_000,
            WeightedShares = 100_000_000m,
            Witnesses = corroborated ? [main] : [],
        };

        var verdict = PerShareScale.Judge(
            [source, candidate],
            split ? [new DateOnly(2025, 2, 5)] : []
        )[1];

        verdict
            .Proof.Should()
            .Be(corrected ? PerShareScaleProof.OwnProduct : PerShareScaleProof.None);
        verdict.Corrected.Should().Be(corrected ? 1.146m : 114_600m);
        verdict.UnitWitness.Should().Be(corrected ? main : null);
        verdict.Witness.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Judge_JsonCentsWithDilutedLine_StillRequiresAPair(bool agrees)
    {
        var line = JsonLine("6108");
        line[1] = line[1] with { OwnRatio = 100, Witnesses = [Witness(61.08m, 2023)] };
        var diluted = line[1] with
        {
            Tag = EsefPerShareReport.DilutedEps,
            Value = 6100m,
            OwnRatio = agrees ? 100m : 1m,
            Witnesses = [],
        };

        var verdicts = PerShareScale.Judge([.. line, diluted], []);

        verdicts[1]
            .Unit.Should()
            .Be(agrees ? PerShareUnitProof.OtherFilingAndOwnProduct : PerShareUnitProof.None);
        verdicts[2]
            .Unit.Should()
            .Be(agrees ? PerShareUnitProof.PairedLine : PerShareUnitProof.None);
        verdicts[2].Corrected.Should().Be(agrees ? 61m : 6100m);
    }

    [Fact]
    public void Judge_JsonYearItsOwnProductProves_LeavesItsSiblingWithheld()
    {
        var verdicts = PerShareScale.Judge(
            [
                Copy(1470m, 2024, Witness(1.47m)) with
                {
                    Product = PerShareScaleProduct.RefutesScale,
                },
                Undoubted(2290m, 2025),
            ],
            []
        );

        verdicts
            .Select(verdict => (verdict.Proof, verdict.Corrected))
            .Should()
            .Equal((PerShareScaleProof.OwnProduct, 1.47m), (PerShareScaleProof.None, 2290m));
        verdicts[1].Witness.Should().BeNull();
    }

    // A JSON report whose money is a thousand times too small has the same product beside a right figure.
    [Fact]
    public void Judge_JsonFigureOnlyItsOwnProductDisputes_LeavesItAsFiled()
    {
        var candidate = Undoubted(49.75m, 2025) with { OwnRatio = 1000m };

        PerShareScale
            .Judge([candidate], [])
            .Single()
            .Proof.Should()
            .Be(PerShareScaleProof.LeftAsFiled);
    }

    // 18.55 a share over 24.1 million of profit is 1.3 million shares; the report files 1.3 billion.
    [Fact]
    public void OwnProduct_Hydratec2025_TheShareCountIsTheMisfiledOne()
    {
        var facts = Excerpt("hydratec-2025-per-share-excerpt.xhtml");
        var eps = facts.First(f => f.Tag == EsefPerShareReport.BasicEps);

        eps.Value.Should().Be(18.55m);
        PerShareScale.Fault(eps).Should().BeNull();
        facts
            .First(f => f.Tag == EsefPerShareReport.WeightedShares)
            .Value.Should()
            .Be(1_299_078_000m);
        PerShareScale.OwnProduct(eps, facts).Should().Be(PerShareScaleProduct.Silent);
    }

    [Fact]
    public void Fault_LuVe2025_EveryPerShareFigureCarriesTheStatementsScale()
    {
        var perShare = Excerpt("luve-2025-per-share-excerpt.xhtml")
            .Where(f => f.Unit == "EUR/shares")
            .ToList();

        perShare.Select(f => f.Value).Should().Equal(1720m, 1550m, 1720m, 1550m);
        perShare
            .Should()
            .OnlyContain(f =>
                PerShareScale.Fault(f) == PerShareScaleFault.FiledScale && f.Decimals == -3
            );
    }

    [Fact]
    public void Fault_RevenioEnglishEdition_OnlyTheCommaBehindALoneZeroIsInDoubt()
    {
        var facts = Excerpt("revenio-2022-en-per-share-excerpt.xhtml");

        facts
            .Select(f => (f.Value, PerShareScale.Fault(f)))
            .Should()
            .Equal(
                (818m, PerShareScaleFault.GroupAfterZero),
                (0.652m, null),
                (818m, PerShareScaleFault.GroupAfterZero),
                (0.652m, null)
            );
    }

    [Fact]
    public void Parse_MartelaAndBioArctic_ReadsTheLostSeparatorAndNothingElse()
    {
        Excerpt("martela-2020-per-share-excerpt.xhtml")
            .Select(f => f.Value)
            .Should()
            .Equal(-4_806_000m, -2_541_000m, -1.16m, -0.61m, -1.16m, -0.61m);
        Excerpt("bioarctic-2024-per-share-excerpt.xhtml")
            .Select(f => (f.Value, f.EarlierReadValue))
            .Should()
            .Equal(
                (-177_079_000m, null),
                (229_249_000m, null),
                (-2000m, -200_000m),
                (2600m, 260_000m),
                (-2000m, -200_000m),
                (2590m, 259_000m)
            );
    }

    // Zotefoams' FY2020 report files 14.87 pence under a unit of pounds, and its FY2021 report 0.1487.
    [Theory]
    [InlineData(
        "0.1487",
        PrintedPerShareUnit.Minor,
        null,
        PerShareUnitProof.OtherFilingAndPrintedUnit
    )]
    [InlineData(
        "0.1487",
        PrintedPerShareUnit.None,
        100,
        PerShareUnitProof.OtherFilingAndOwnProduct
    )]
    // Never one proof alone: a share consolidation leaves the same pair, and most correct figures are printed in pence.
    [InlineData("0.1487", PrintedPerShareUnit.None, null, PerShareUnitProof.None)]
    [InlineData(null, PrintedPerShareUnit.Minor, 100, PerShareUnitProof.None)]
    // The page or the profit says the larger figure is the right one.
    [InlineData("0.1487", PrintedPerShareUnit.Main, 100, PerShareUnitProof.None)]
    [InlineData("0.1487", PrintedPerShareUnit.Minor, 1, PerShareUnitProof.None)]
    // Only the same digits.
    [InlineData("0.149", PrintedPerShareUnit.Minor, null, PerShareUnitProof.None)]
    [InlineData("-0.1487", PrintedPerShareUnit.Minor, null, PerShareUnitProof.None)]
    public void Judge_FigureInPence_TakesTwoProofs(
        string other,
        PrintedPerShareUnit printed,
        int? ownRatio,
        PerShareUnitProof expected
    )
    {
        PerShareScaleWitness[] witnesses =
            other == null ? [] : [Witness(decimal.Parse(other, CultureInfo.InvariantCulture))];

        var verdict = PerShareScale
            .Judge([InPence(14.87m, printed, ownRatio, witnesses)], [])
            .Single();

        verdict.Unit.Should().Be(expected);
        verdict.Proof.Should().Be(PerShareScaleProof.LeftAsFiled, "nothing is withheld for a unit");
        verdict.IsCorrected.Should().Be(expected != PerShareUnitProof.None);
        verdict.Corrected.Should().Be(verdict.IsCorrected ? 0.1487m : 14.87m);
    }

    // Vistry's FY2022 report files 114.6 pence at a scale of thousands. The report before it states 114.6, which proves the
    // scale and says nothing about the unit: only a report in pounds does, and that one is invented here.
    [Theory]
    [InlineData(false, false, PrintedPerShareUnit.Minor, null, "114.6")]
    [InlineData(true, false, PrintedPerShareUnit.Minor, null, "1.146")]
    [InlineData(true, false, PrintedPerShareUnit.None, 100_000, "1.146")]
    [InlineData(true, false, PrintedPerShareUnit.None, null, "114.6")]
    [InlineData(true, false, PrintedPerShareUnit.Main, 100_000, "114.6")]
    // The profit agrees with the figure once its scale is gone.
    [InlineData(true, false, PrintedPerShareUnit.Minor, 1000, "114.6")]
    // The other report's own figure is stored in pounds by then; what it filed still proves the scale.
    [InlineData(true, true, PrintedPerShareUnit.Minor, null, "1.146")]
    public void Judge_CorrectedScale_IsNoProofOfTheUnit(
        bool inPounds,
        bool otherIsCorrected,
        PrintedPerShareUnit printed,
        int? ownRatio,
        string expected
    )
    {
        var other = otherIsCorrected
            ? Witness(1.146m) with
            {
                BeforeUnit = 114.6m,
            }
            : Witness(114.6m);
        var candidate = Candidate(
            114_600m,
            2023,
            witnesses: inPounds ? [other, Witness(1.146m)] : [other]
        ) with
        {
            PrintedUnit = printed,
            OwnRatio = ownRatio,
        };

        var verdict = PerShareScale.Judge([candidate], []).Single();

        verdict.Proof.Should().Be(PerShareScaleProof.OtherFiling);
        verdict.Corrected.Should().Be(decimal.Parse(expected, CultureInfo.InvariantCulture));
        (verdict.Unit != PerShareUnitProof.None).Should().Be(expected == "1.146");
    }

    // A figure withheld for its scale has no value to judge the unit of.
    [Fact]
    public void Judge_UnprovenScale_IsNotJudgedForItsUnit()
    {
        var candidate = Candidate(114_600m, 2023, witnesses: Witness(1.146m)) with
        {
            PrintedUnit = PrintedPerShareUnit.Minor,
        };

        PerShareScale.Judge([candidate], []).Single().IsCorrected.Should().BeFalse();
    }

    [Fact]
    public void Judge_FigureInPence_NeedsATaggedReportAndNoSplitBetween()
    {
        var candidate = InPence(36.9m, witnesses: Witness(0.369m));
        var untagged = candidate with
        {
            Witnesses = [Witness(0.369m) with { IsTaggedReport = false }],
        };
        var consolidated = candidate with
        {
            WeightedShares = 1_000_000m,
            Witnesses = [Witness(0.369m) with { WeightedShares = 100_000_000m }],
        };

        PerShareScale.Judge([candidate], []).Single().IsCorrected.Should().BeTrue();
        PerShareScale.Judge([untagged], []).Single().IsCorrected.Should().BeFalse();
        PerShareScale.Judge([consolidated], []).Single().IsCorrected.Should().BeFalse();
        PerShareScale
            .Judge([candidate], [new DateOnly(2025, 2, 1)])
            .Single()
            .IsCorrected.Should()
            .BeFalse();
    }

    // One year proven says nothing about the other: a report can restate only one of them.
    [Fact]
    public void Judge_FigureInPence_DoesNotProveTheSameLineOfTheOtherYear()
    {
        PerShareScale
            .Judge([InPence(36.9m, witnesses: Witness(0.369m)), InPence(16.9m)], [])
            .Select(verdict => verdict.IsCorrected)
            .Should()
            .Equal(true, false);
    }

    // LSL's FY2024 report files 16.9 and 16.8 pence; the next one states 0.170 and 0.168, so only diluted has its exact
    // digits. Both change or neither does.
    [Theory]
    [InlineData("16.9", PrintedPerShareUnit.Minor, null, "0.169", "0.168")]
    [InlineData("16.9", PrintedPerShareUnit.None, 100, "0.169", "0.168")]
    // The report does not say of the basic figure that it is in pence.
    [InlineData("16.9", PrintedPerShareUnit.None, null, "16.9", "16.8")]
    [InlineData("16.9", PrintedPerShareUnit.Main, null, "16.9", "16.8")]
    [InlineData("16.9", PrintedPerShareUnit.Minor, 1, "16.9", "16.8")]
    // Filed in pounds beside diluted pence, it is right already.
    [InlineData("0.169", PrintedPerShareUnit.None, null, "0.169", "0.168")]
    // A loss beside a profit is no pair.
    [InlineData("-16.9", PrintedPerShareUnit.None, null, "-16.9", "0.168")]
    public void Judge_OnlyDilutedHasBothProofs_BasicGoesWithItOrBothStay(
        string filed,
        PrintedPerShareUnit printed,
        int? ownRatio,
        string expectedBasic,
        string expectedDiluted
    )
    {
        var basic = InPence(decimal.Parse(filed, CultureInfo.InvariantCulture), printed, ownRatio);
        var diluted = InPence(16.8m, witnesses: Witness(0.168m)) with
        {
            Tag = EsefPerShareReport.DilutedEps,
        };

        foreach (var filing in new[] { new[] { basic, diluted }, [diluted, basic] })
            PerShareScale
                .Judge(filing, [])
                .ToDictionary(verdict => verdict.Candidate.Tag, verdict => verdict.Corrected)
                .Should()
                .BeEquivalentTo(
                    new Dictionary<string, decimal>
                    {
                        [basic.Tag] = decimal.Parse(expectedBasic, CultureInfo.InvariantCulture),
                        [diluted.Tag] = decimal.Parse(
                            expectedDiluted,
                            CultureInfo.InvariantCulture
                        ),
                    }
                );
    }

    // Another year or another line family is no pair.
    [Fact]
    public void Judge_DilutedOfAnotherYearOrFamily_LeavesTheProvenBasicAlone()
    {
        var basic = InPence(16.9m, witnesses: Witness(0.169m));
        var otherYear = InPence(16.8m, PrintedPerShareUnit.None) with
        {
            Tag = EsefPerShareReport.DilutedEps,
            PeriodStart = basic.PeriodStart.AddYears(-1),
            PeriodEnd = basic.PeriodEnd.AddYears(-1),
        };
        var otherFamily = InPence(16.8m, PrintedPerShareUnit.None) with
        {
            Tag = "DilutedEarningsLossPerShareFromContinuingOperations",
        };

        PerShareScale
            .Judge([basic, otherYear, otherFamily], [])
            .Select(verdict => verdict.Corrected)
            .Should()
            .Equal(0.169m, 16.8m, 16.8m);
    }

    private static PerShareScaleCandidate InPence(
        decimal value,
        PrintedPerShareUnit printed = PrintedPerShareUnit.Minor,
        decimal? ownRatio = null,
        params PerShareScaleWitness[] witnesses
    ) =>
        Candidate(value, 2024, scale: 0, witnesses: witnesses) with
        {
            Fault = PerShareScaleFault.MinorUnit,
            PrintedUnit = printed,
            OwnRatio = ownRatio,
        };

    private static List<ParsedXbrlFact> Excerpt(string name) =>
        EsefInlineXbrlParser.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestAssets", "Esef", name))
        );

    private static List<ParsedXbrlFact> Parse(EsefPerShareReport report) =>
        new InlineXbrlParser().Parse(report.Build(Lei));

    private static PerShareScaleCandidate Candidate(
        decimal value,
        int year,
        string tag = EsefPerShareReport.BasicEps,
        int scale = 3,
        params PerShareScaleWitness[] witnesses
    ) =>
        new(
            PerShareScaleFault.FiledScale,
            tag,
            "EUR/shares",
            new DateOnly(year, 1, 1),
            new DateOnly(year, 12, 31),
            value,
            scale,
            Filed,
            null,
            PerShareScaleProduct.Silent,
            witnesses
        );

    private static PerShareScaleCandidate Copy(
        decimal value,
        int year,
        params PerShareScaleWitness[] witnesses
    ) =>
        Candidate(value, year, witnesses: witnesses) with
        {
            Fault = PerShareScaleFault.UnscaledCopy,
        };

    private static PerShareScaleCandidate Undoubted(decimal value, int year) =>
        Candidate(value, year, scale: 0) with
        {
            Fault = PerShareScaleFault.MinorUnit,
        };

    private static PerShareScaleWitness Witness(decimal value, int year = 2024) =>
        new("other", OtherFiled, new DateOnly(year, 12, 31), value, null);
}
