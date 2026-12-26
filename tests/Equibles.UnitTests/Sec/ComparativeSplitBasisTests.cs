using Equibles.CorporateActions.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.UnitTests.Sec;

public class ComparativeSplitBasisTests
{
    private static readonly Guid Listing = Guid.NewGuid();
    private static readonly Guid Issuer = Guid.NewGuid();

    private static StockSplit Split(DateOnly date, decimal from, decimal to = 1) =>
        new()
        {
            EquityIssuerId = Issuer,
            EquityListingId = Listing,
            EffectiveDate = date,
            Numerator = to,
            Denominator = from,
        };

    private static readonly StockSplit[] History =
    [
        Split(new(2024, 2, 16), 10),
        Split(new(2024, 11, 12), 24),
        Split(new(2025, 8, 11), 50),
    ];

    private const string Basic = "EarningsPerShareBasic";
    private const string Diluted = "EarningsPerShareDiluted";
    private const string Combined = "EarningsPerShareBasicAndDiluted";
    private const string Shares = "WeightedAverageNumberOfSharesOutstandingBasic";
    private const string DilutedShares = "WeightedAverageNumberOfDilutedSharesOutstanding";
    private const string BothShares = "WeightedAverageNumberOfShareOutstandingBasicAndDiluted";
    private const string Income = "NetIncomeLossAvailableToCommonStockholdersBasic";
    private const string DilutedIncome = "NetIncomeLossAvailableToCommonStockholdersDiluted";

    private readonly Dictionary<string, Guid> _concepts = [];

    private SplitBasisFact[] Filing(
        DateOnly start,
        DateOnly end,
        string accession,
        DateOnly filed,
        decimal eps,
        decimal shares,
        decimal income,
        string tag = Basic,
        int incomeDecimals = 0
    )
    {
        SplitBasisFact Line(string name, string unit, decimal value, int decimals)
        {
            _concepts.TryAdd(name, Guid.NewGuid());
            return SplitBasisFact.From(
                new FinancialFact
                {
                    EquityIssuerId = Issuer,
                    FinancialConceptId = _concepts[name],
                    PeriodStart = start,
                    PeriodEnd = end,
                    FiledDate = filed,
                    AccessionNumber = accession,
                    Value = value,
                    Unit = unit,
                    Decimals = decimals,
                },
                Listing,
                "common share",
                FactTaxonomy.UsGaap,
                name
            );
        }
        return
        [
            Line(tag, "USD/shares", eps, 2),
            Line(
                tag switch
                {
                    Combined => BothShares,
                    Diluted => DilutedShares,
                    _ => Shares,
                },
                "shares",
                shares,
                0
            ),
            Line(tag == Diluted ? DilutedIncome : Income, "USD", income, incomeDecimals),
        ];
    }

    private SplitBasisFact[] Pair()
    {
        DateOnly start = new(2022, 10, 1),
            end = new(2022, 12, 31);
        var before = Filing(
            start,
            end,
            "0001493152-23-005034",
            new(2023, 2, 14),
            -0.16m,
            17850182,
            -2769873
        );
        var after = Filing(
            start,
            end,
            "0001493152-24-005469",
            new(2024, 2, 8),
            -1.55m,
            1785018,
            -2769873
        );
        return [.. before, .. after];
    }

    private SplitBasisFact[] Shineco()
    {
        var facts = Pair();
        // Both EPS tables explicitly tie the loss available to common to the per-share figure.
        foreach (var i in new[] { 0, 3 })
        {
            facts[i] = facts[i] with { Statement = new(-2769873, 0, "USD") };
            facts[i + 2] = facts[i + 2] with { Tag = "NetIncomeLoss", Value = -2772511 };
        }
        return facts;
    }

    private static SplitBasisEvaluation Judge(
        SplitBasisFact[] facts,
        StockSplit[] splits = null,
        int index = 3,
        DateOnly? asOf = null,
        DateOnly? historyFrom = null
    ) =>
        ComparativeSplitBasis.Evaluate(
            facts[index],
            facts,
            splits ?? History,
            historyFrom ?? facts.Min(f => f.PeriodStart),
            asOf ?? new DateOnly(2026, 12, 1)
        );

    [Fact]
    public void Evaluate_ShinecoComparative_OnlyLaterSplitsApply()
    {
        var facts = Shineco();
        var result = Judge(facts);
        var laterOnly = FactSplitBasis.Restate(
            facts[3].Value,
            FactSplitKind.PerShare,
            facts[3].PeriodEnd,
            facts[3].FiledDate,
            History[1..],
            Listing
        );
        result.Restatement.Should().Be(laterOnly);
        result.ArithmeticValue.Should().BeApproximately(-1860m, 0.00001m);
        var finding = result.Findings.Should().ContainSingle().Which;
        finding.Outcome.Should().Be(SplitBasisOutcome.Reflected);
        finding.Event.Select(x => x.Id).Should().Equal(History[0].Id);
        result.Dependencies.Should().BeEquivalentTo(facts);
        result.KnownOn.Should().Be(new DateOnly(2024, 2, 8));
        result.Fact.Should().Be(facts[3]);
        Judge(facts, index: 4).ArithmeticValue.Should().BeApproximately(1785018m / 1200, 0.00001m);
        Judge(facts, index: 0).ArithmeticValue.Should().BeApproximately(-1920m, 0.00001m);
        facts[3].Value.Should().Be(-1.55m);
    }

    [Fact]
    public void Evaluate_CytoriLegalAndTradingDates_AbsorbsTheWholeEventOnce()
    {
        DateOnly start = new(2015, 1, 1),
            end = new(2015, 3, 31);
        SplitBasisFact[] facts =
        [
            .. Filing(
                start,
                end,
                "0001140361-15-018816",
                new(2015, 5, 11),
                -0.21m,
                106208857,
                -22619000,
                Combined,
                -3
            ),
            .. Filing(
                start,
                end,
                "0001140361-16-064315",
                new(2016, 5, 10),
                -3.19m,
                7080590,
                -22619000,
                Combined,
                -3
            ),
        ];
        StockSplit[] splits = [Split(new(2016, 5, 12), 15), Split(new(2016, 5, 10), 30, 2)];
        var result = Judge(facts, splits);
        result
            .Findings.Single()
            .Event.Select(x => x.Id)
            .Should()
            .BeEquivalentTo(splits.Select(x => x.Id));
        result.ArithmeticValue.Should().Be(-3.19m);
        Judge(facts, splits, 4).ArithmeticValue.Should().Be(7080590);
        Judge(facts, splits, 0).ArithmeticValue.Should().BeApproximately(-3.15m, 0.00001m);
        Judge(facts, splits, asOf: new(2016, 5, 11)).ArithmeticValue.Should().BeNull();
    }

    [Fact]
    public void Evaluate_TopShipsConflictingCountAndSign_RefusesBothLines()
    {
        DateOnly start = new(2019, 1, 1),
            end = new(2019, 6, 30);
        const string accession = "0000919574-20-004917";
        DateOnly filed = new(2020, 8, 7);
        // The earlier day is synthetic. Only the order of the two filings matters here.
        var prior = Filing(
            start,
            end,
            "0000919574-19-005683",
            new(2019, 9, 1),
            -11.59m,
            1313102,
            -15219000,
            Combined,
            -3
        );
        var current = Filing(start, end, accession, filed, -289.75m, 52524, 15219000, Combined, -3);
        var conflicting = Filing(start, end, accession, filed, -289.75m, 52524000, -15219000)[1];
        current[0] = current[0] with { Statement = new(-15219000, -3, "USD") };
        SplitBasisFact[] facts =
        [
            .. prior,
            .. current,
            conflicting,
            current[2] with
            {
                ConceptId = Guid.NewGuid(),
                Tag = "NetIncomeLoss",
                Value = -628000,
            },
        ];
        StockSplit[] splits = [Split(new(2020, 8, 10), 25)];
        foreach (var index in new[] { 3, 4, 6 })
            Refused(Judge(facts, splits, index));
        Refused(Judge(facts[..6], splits));
        facts[5] = facts[5] with { Value = -15219000 };
        Refused(Judge(facts, splits));
    }

    [Fact]
    public void Evaluate_LandmarkMissingDividend_DoesNotAssignItsChangeToNextDividend()
    {
        DateOnly start = new(2017, 7, 1),
            end = new(2017, 9, 30);
        var prior = Filing(
            start,
            end,
            "before",
            new(2017, 11, 8),
            -0.69m,
            3872829,
            -2661000,
            Basic,
            -3
        );
        var later = Filing(
            start,
            end,
            "0001493152-18-015458",
            new(2018, 11, 8),
            -0.65m,
            4066470,
            -2661000,
            Basic,
            -3
        );
        var current = Filing(
            new(2018, 7, 1),
            new(2018, 9, 30),
            later[0].AccessionNumber,
            later[0].FiledDate,
            0.73m,
            4158016,
            3020000,
            Basic,
            -3
        );
        var next = Filing(
            new(2018, 7, 1),
            new(2018, 9, 30),
            "after",
            new(2019, 11, 8),
            0.69m,
            4365917,
            3020000,
            Basic,
            -3
        );
        StockSplit[] splits = [Split(new(2018, 11, 30), 100, 105)];
        Refused(
            ComparativeSplitBasis.Evaluate(
                later[0],
                [.. prior, .. later],
                splits,
                null,
                new(2019, 1, 1)
            )
        );
        Refused(Judge([.. prior, .. later], splits, historyFrom: new(2018, 1, 1)));
        // A December 2017 date stands for the dividend identified in the filing.
        later[0] = later[0] with
        {
            Statement = new(-2661000, -3, "USD", new(2017, 12, 1)),
        };
        SplitBasisFact[] facts = [.. prior, .. later, .. current, .. next];
        Refused(Judge(facts, splits));
        Judge(facts, splits, 6).ArithmeticValue.Should().BeApproximately(0.73m / 1.05m, 0.00001m);
        Judge(facts, splits, 9).ArithmeticValue.Should().Be(0.69m);
    }

    [Fact]
    public void Evaluate_DgnxReciprocalEvents_NoUniqueBasisForUnchangedAmendment()
    {
        DateOnly start = new(2022, 4, 1),
            end = new(2023, 3, 31);
        SplitBasisFact[] facts =
        [
            .. Filing(start, end, "annual", new(2025, 7, 14), -0.97m, 9497240, 0)[..2],
            .. Filing(start, end, "amendment", new(2026, 2, 9), -0.97m, 9497240, 0)[..2],
        ];
        Refused(Judge(facts, [Split(new(2025, 9, 9), 1, 8), Split(new(2026, 4, 28), 8)], 2));
    }

    [Fact]
    public void Evaluate_VinoPreviousSplitExplainsMove_KeepsNextFactor()
    {
        DateOnly start = new(2022, 1, 1),
            end = new(2022, 12, 31);
        SplitBasisFact[] facts =
        [
            .. Filing(start, end, "annual", new(2023, 4, 17), -12.33m, 1764831, -21753037),
            .. Filing(start, end, "comparative", new(2024, 4, 30), -123.26m, 176483, -21753037),
        ];
        var result = Judge(facts, [Split(new(2023, 9, 25), 10), Split(new(2024, 5, 1), 10)]);
        result.ArithmeticValue.Should().Be(-1232.6m);
    }

    private static void Refused(SplitBasisEvaluation result)
    {
        result.Findings.Should().Contain(x => x.Outcome == SplitBasisOutcome.Unresolved);
        result.ArithmeticValue.Should().BeNull();
        result.Restatement.Value.Should().Be(result.Fact.Value);
        result.Restatement.Unresolved.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_ExplicitEpsTable_CanSupplyTheCommonNumerator()
    {
        var facts = Shineco();
        Judge(facts).ArithmeticValue.Should().BeApproximately(-1860m, 0.00001m);
        facts[0] = facts[0] with { Statement = null };
        Refused(Judge(facts));
    }

    [Fact]
    public void Evaluate_UnpairedSiblingAndProvenOrdinarySibling_AreIndependent()
    {
        var facts = Shineco();
        var old = Filing(
            new(2022, 1, 1),
            new(2022, 12, 31),
            facts[0].AccessionNumber,
            facts[0].FiledDate,
            2,
            100,
            200
        );
        var current = Filing(
            old[0].PeriodStart,
            old[0].PeriodEnd,
            facts[3].AccessionNumber,
            facts[3].FiledDate,
            2,
            100,
            200
        );
        Refused(Judge([.. facts, .. current], index: 6));
        var ordinary = Judge([.. facts, .. old, .. current], index: 9);
        ordinary.Findings.Single().Outcome.Should().Be(SplitBasisOutcome.Ordinary);
        ordinary.ArithmeticValue.Should().BeApproximately(24000, 0.00001m);
        Judge([.. facts, current[0] with { DimensionsKey = "other" }], index: 6)
            .Findings.Should()
            .BeEmpty();
        Judge([.. facts, current[0] with { Unit = "EUR/shares" }], index: 6)
            .Findings.Should()
            .BeEmpty();
    }

    [Fact]
    public void Evaluate_DilutedEps_RequiresDilutedNumerator()
    {
        var facts = Pair();
        for (var i = 0; i < 6; i += 3)
        {
            facts[i] = facts[i] with { Tag = Diluted };
            facts[i + 1] = facts[i + 1] with { Tag = DilutedShares };
        }
        Refused(Judge(facts));
        foreach (var i in new[] { 2, 5 })
            facts[i] = facts[i] with { Tag = DilutedIncome };
        Judge(facts).Findings.Single().Outcome.Should().Be(SplitBasisOutcome.Reflected);
    }

    [Fact]
    public void Evaluate_ContradictionsOrMissingPrecision_DoNotProveTheRatio()
    {
        var facts = Pair();
        foreach (var i in Enumerable.Range(0, facts.Length))
        {
            var copy = facts.ToArray();
            copy[i] = copy[i] with { Decimals = null };
            Refused(Judge(copy));
        }
        foreach (
            var other in new[]
            {
                facts[5] with
                {
                    Value = -2769875,
                },
                facts[5] with
                {
                    Unit = "EUR",
                },
                facts[5] with
                {
                    DimensionsKey = "other",
                },
                facts[5] with
                {
                    ListingId = Guid.NewGuid(),
                },
                facts[5] with
                {
                    IssuerId = Guid.NewGuid(),
                },
                facts[5] with
                {
                    AccessionNumber = "other",
                },
                facts[5] with
                {
                    PeriodStart = new(2022, 9, 30),
                },
                facts[5] with
                {
                    Tag = "NetIncomeLoss",
                },
            }
        )
            Refused(Judge([.. facts[..5], other]));
        foreach (
            var other in new[]
            {
                facts[4] with
                {
                    Value = 17850182,
                },
                facts[4] with
                {
                    Value = 1785020,
                },
                facts[4] with
                {
                    Value = 0,
                },
                facts[4] with
                {
                    ConceptId = Guid.NewGuid(),
                },
            }
        )
            Refused(Judge([.. facts[..4], other, facts[5]]));
        foreach (var value in new[] { 0m, -0.16m, -1.56m, 1.55m })
            Refused(Judge([.. facts[..3], facts[3] with { Value = value }, .. facts[4..]]));
        facts[2] = facts[2] with { Value = -2000000 };
        facts[5] = facts[5] with { Value = -2000000 };
        Refused(Judge(facts));
    }

    [Fact]
    public void Evaluate_FutureProofCannotBeBorrowedOrUsedBeforeTrading()
    {
        var facts = Shineco();
        Judge(facts, index: 0).Findings.Should().BeEmpty();
        var early = Judge(facts, asOf: new(2024, 2, 15));
        early.ArithmeticValue.Should().BeNull();
        Judge(facts, asOf: new(2024, 2, 16)).ArithmeticValue.Should().Be(-1.55m);
        Judge(facts, asOf: new(2024, 11, 12))
            .ArithmeticValue.Should()
            .BeApproximately(-37.2m, 0.00001m);
        var distant = Split(new(2024, 5, 1), 10);
        Judge(facts, [distant]).ArithmeticValue.Should().Be(-1.55m);
    }

    [Fact]
    public void Evaluate_AdoptedSiblingsAndRevisions_AlwaysUsesFreshGroupAndFacts()
    {
        var facts = Shineco();
        var a = Split(new(2024, 2, 16), 10);
        var b = Split(new(2024, 2, 18), 10);
        foreach (var row in new[] { a, b })
        {
            row.EquityListingId = Guid.NewGuid();
            row.ShareCountEvidence = StockSplitShareCountEvidence.Confirmed;
            row.ShareCountEvidenceAsOf = facts[3].FiledDate;
        }
        var original = Judge(facts, [a, b]);
        original.Findings.Single().Event.Should().HaveCount(2);
        original.ArithmeticValue.Should().Be(-1.55m);
        b.Denominator = 20;
        Refused(Judge(facts, [a, b]));
        original.Findings.Single().Event.Last().Denominator.Should().Be(10);
        b.Denominator = 10;
        b.EffectiveDate = new(2024, 2, 19);
        Judge(facts, [a, b])
            .Findings.Single()
            .Event.Last()
            .EffectiveDate.Should()
            .Be(b.EffectiveDate);
        Judge(facts, []).Findings.Should().BeEmpty();
        facts[4] = facts[4] with { Value = 1 };
        Refused(Judge(facts, [a, b]));
        original.Dependencies.Should().Contain(x => x.Value == 1785018);
    }

    [Fact]
    public void Evaluate_RepeatedPriorOrCancelledProduct_CannotIdentifyOneEarlySplit()
    {
        var facts = Shineco();
        Refused(Judge(facts, [Split(new(2023, 1, 5), 10), History[0]]));
        Refused(Judge(facts, [History[0], Split(new(2024, 5, 10), 10)]));
        Refused(
            Judge(facts, [Split(new(2023, 4, 1), 2), Split(new(2023, 6, 1), 1, 2), History[0]])
        );
        Refused(Judge(facts, [Split(new(2023, 6, 1), 3), History[0]]));
        Refused(Judge(facts, [Split(new(2023, 6, 1), 0), History[0]]));
        Refused(Judge(facts, [Split(new(2024, 2, 16), decimal.MaxValue), History[0]]));
        Refused(Judge(facts, [Split(new(2024, 2, 16), 0)]));
    }

    [Fact]
    public void Evaluate_EarlierFilingAlreadyAbsorbedTheEvent_DoesNotResetItsBasis()
    {
        var facts = Shineco();
        var amendment = facts[3..]
            .Select(x => x with { FiledDate = new(2024, 2, 13), AccessionNumber = "amended" })
            .ToArray();
        Judge([.. facts, .. amendment], index: 6)
            .ArithmeticValue.Should()
            .BeApproximately(-1860, 0.00001m);
        amendment[0] = amendment[0] with { Value = -15.50m };
        amendment[1] = amendment[1] with { Value = 178502 };
        Refused(Judge([.. facts, .. amendment], index: 6));
    }

    [Fact]
    public void Evaluate_SameValueOnOrdinaryBasis_StillNeedsAllThreeSplits()
    {
        var facts = Pair();
        for (var i = 0; i < 3; i++)
            facts[i] = facts[i] with { Value = facts[i + 3].Value };
        var current = facts[3];
        var filingBasis = FactSplitBasis.Restate(
            current.Value,
            FactSplitKind.PerShare,
            current.PeriodEnd,
            current.FiledDate,
            History,
            Listing
        );
        var ordinary = Judge(facts);
        ordinary.Findings.Single().Outcome.Should().Be(SplitBasisOutcome.Ordinary);
        ordinary.Restatement.Should().Be(filingBasis);
        ordinary.ArithmeticValue.Should().BeApproximately(-18600m, 0.00001m);
    }

    [Fact]
    public void Evaluate_OneVintageOrAnotherSecurity_CannotEstablishBasis()
    {
        var facts = Pair();
        var current = facts[3..];
        var one = Judge(current, index: 0);
        one.Findings.Should().BeEmpty();
        one.ArithmeticValue.Should().BeApproximately(-18600m, 0.00001m);
        var other = facts[..3].Select(f => f with { ReportingUnit = "receipt" });
        Judge([.. other, .. current]).Findings.Should().BeEmpty();
        var observed = facts[4] with
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        Action evaluate = () => Judge([observed], index: 0);
        evaluate.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("edinet:SingleClassOrdinarySharesIssued")]
    [InlineData("dart:SingleClassOrdinarySharesIssued")]
    public void Evaluate_IssuedCount_CannotServeAsWeightedAverageShares(string tag)
    {
        var facts = Pair();
        Judge(facts, index: 4).Findings.Single().Outcome.Should().Be(SplitBasisOutcome.Reflected);
        Judge(facts).Findings.Single().Outcome.Should().Be(SplitBasisOutcome.Reflected);

        // Keep the valid duration and exact row so only the concept disqualifies the target.
        facts[4] = facts[4] with
        {
            Taxonomy = FactTaxonomy.Custom,
            Tag = tag,
        };
        Action evaluate = () => Judge(facts, index: 4);
        var error = evaluate.Should().ThrowExactly<ArgumentException>().Which;
        error.ParamName.Should().Be("target");
        error.Message.Should().StartWith("Expected filed EPS or weighted-average shares.");

        // Even matching issued counts in both filings cannot prove the EPS denominator.
        facts[1] = facts[1] with
        {
            Taxonomy = FactTaxonomy.Custom,
            Tag = tag,
        };
        Refused(Judge(facts));
    }

    [Fact]
    public void Evaluate_AmbiguousEpsOrSameDayVersions_RefusesToChooseOne()
    {
        var facts = Pair();
        Refused(
            Judge([
                .. facts,
                facts[3] with
                {
                    Value = -2m,
                    ConceptId = Guid.NewGuid(),
                    Tag = Combined,
                },
            ])
        );
        Refused(Judge([.. facts, facts[0] with { Value = -1m, AccessionNumber = "conflict" }]));
        var future = facts[3] with
        {
            Value = -2,
            AccessionNumber = "later",
            FiledDate = new(2024, 2, 9),
        };
        var split = Split(new(2024, 2, 16), 10);
        split.PerShareEvidence = StockSplitPerShareEvidence.Unmoved;
        split.PerShareEvidenceAsOf = new(2024, 3, 1);
        var result = Judge([.. facts, future], [split], asOf: new(2024, 2, 29));
        result.ArithmeticValue.Should().Be(-1.55m);
        result.Dependencies.Should().NotContain(future);
    }

    [Fact]
    public void Evaluate_InterveningProduct_RequiresEveryFactorExactlyOnce()
    {
        var facts = Pair();
        var prior = Split(new(2023, 9, 25), 2);
        var next = Split(new(2024, 2, 16), 5);
        var after = Split(new(2024, 11, 12), 24);
        var result = Judge(facts, [after, next, prior]);
        result.ArithmeticValue.Should().BeApproximately(-37.2m, 0.00001m);
        result.Findings.Single().Event.Single().Id.Should().Be(next.Id);
        var tooMany = Enumerable
            .Range(1, 13)
            .Select(i => Split(new DateOnly(2023, 1, 1).AddDays(25 * i), 2));
        Refused(Judge(facts, [.. tooMany, next]));
    }

    [Fact]
    public void Evaluate_CrossSourceDuplicateAndOtherListing_DoNotAddFactors()
    {
        var facts = Pair();
        var duplicate = Split(new(2024, 3, 7), 10);
        duplicate.Source = StockSplitSource.SecFiling;
        var other = Split(new(2024, 2, 10), 20);
        other.EquityListingId = Guid.NewGuid();
        var result = Judge(facts, [History[0], duplicate, other]);
        result.ArithmeticValue.Should().Be(-1.55m);
        result
            .Findings.Single()
            .Event.Select(row => row.Id)
            .Should()
            .Equal(History[0].Id, duplicate.Id);
    }

    [Fact]
    public void Evaluate_ExactOrCoarsePrecision_CannotInventAnEpsMove()
    {
        var facts = Pair();
        facts[0] = facts[0] with { Decimals = int.MaxValue };
        Refused(Judge(facts));
        facts[0] = facts[0] with { Decimals = int.MinValue };
        Refused(Judge(facts));
        var exact = Pair();
        decimal[] values = [2, 100, 200, 20, 10, 200];
        for (var i = 0; i < exact.Length; i++)
            exact[i] = exact[i] with { Value = values[i], Decimals = int.MaxValue };
        Judge(exact, [History[0]]).ArithmeticValue.Should().Be(20);
        exact[3] = exact[3] with { Value = 20.000000000000000000000000001m };
        Refused(Judge(exact, [History[0]]));
    }

    private SplitBasisFact[] SingleFiling() =>
        Filing(new(2024, 1, 1), new(2024, 12, 31), "annual", new(2025, 2, 10), 2, 100, 200);

    [Fact]
    public void Evaluate_PriceOnlyFactor_RespectsDestinationVerdictDay()
    {
        var facts = SingleFiling();
        var spin = Split(new(2025, 6, 2), 1000, 1281);
        spin.ShareCountEvidence = StockSplitShareCountEvidence.Contradicted;
        spin.ShareCountEvidenceAsOf = new(2025, 7, 30);
        Judge(facts, [spin], 0, new(2025, 7, 29)).ArithmeticValue.Should().Be(2m / 1.281m);
        Judge(facts, [spin], 1, new(2025, 7, 29)).ArithmeticValue.Should().Be(128.1m);
        Judge(facts, [spin], 0, new(2025, 7, 30)).ArithmeticValue.Should().Be(2m);
        Judge(facts, [spin], 1).ArithmeticValue.Should().Be(100m);
    }

    [Fact]
    public void Evaluate_ConfirmedSibling_AdoptsOnlyAtDestination()
    {
        var facts = SingleFiling();
        var sibling = Split(new(2025, 6, 2), 10);
        sibling.EquityListingId = Guid.NewGuid();
        sibling.ShareCountEvidence = StockSplitShareCountEvidence.Confirmed;
        sibling.ShareCountEvidenceAsOf = new(2025, 7, 30);
        Judge(facts, [sibling], 0, new(2025, 7, 29)).ArithmeticValue.Should().Be(2);
        Judge(facts, [sibling], 1, new(2025, 7, 29)).ArithmeticValue.Should().Be(100);
        var after = Judge(facts, [sibling], 0, new(2025, 7, 30));
        after.ArithmeticValue.Should().Be(20);
        after.History.Single().ShareCountEvidence.Should().BeNull();
        after
            .DestinationHistory.Single()
            .ShareCountEvidence.Should()
            .Be(StockSplitShareCountEvidence.Confirmed);
        after.Findings.Should().BeEmpty();
        Judge(facts, [sibling], 1).ArithmeticValue.Should().Be(10);
    }

    [Theory]
    [InlineData(StockSplitSource.Manual)]
    [InlineData(StockSplitSource.SecFiling)]
    public void Evaluate_UndatedVerdicts_RequiresAnAuthoritativeGroup(StockSplitSource source)
    {
        var facts = SingleFiling();
        var authoritative = Split(new(2025, 6, 2), 10);
        authoritative.Source = source;
        authoritative.ShareCountEvidence = StockSplitShareCountEvidence.Confirmed;
        var duplicate = Split(new(2025, 6, 3), 20);
        duplicate.ShareCountEvidence = StockSplitShareCountEvidence.Contradicted;
        Judge(facts, [duplicate], 0).ArithmeticValue.Should().Be(40);
        Judge(facts, [duplicate, authoritative], 0).ArithmeticValue.Should().Be(20);
        Judge(facts, [duplicate, authoritative], 1).ArithmeticValue.Should().Be(10);
        authoritative.EquityListingId = Guid.NewGuid();
        Judge(facts, [duplicate, authoritative], 0).ArithmeticValue.Should().Be(20);
    }

    [Fact]
    public void Evaluate_ChangedReflectedGroup_CannotReuseExemption()
    {
        var facts = Shineco();
        var split = Split(new(2024, 2, 16), 10);
        var sibling = Split(new(2024, 2, 18), 20);
        sibling.EquityListingId = Guid.NewGuid();
        sibling.ShareCountEvidence = StockSplitShareCountEvidence.Confirmed;
        sibling.ShareCountEvidenceAsOf = new(2024, 4, 30);
        Judge(facts, [split, sibling], asOf: new(2024, 4, 29)).ArithmeticValue.Should().Be(-1.55m);
        Judge(facts, [split, sibling], asOf: new(2024, 4, 30)).ArithmeticValue.Should().BeNull();
        sibling.Denominator = 10;
        Judge(facts, [split, sibling]).ArithmeticValue.Should().BeNull();
        split.ShareCountEvidence = StockSplitShareCountEvidence.Confirmed;
        split.ShareCountEvidenceAsOf = new(2024, 4, 30);
        Judge(facts, [split]).ArithmeticValue.Should().Be(-1.55m);
    }

    [Fact]
    public void Evaluate_LaterRefutation_PreservesAttributionButBlocksArithmetic()
    {
        var facts = Shineco();
        var split = Split(new(2024, 2, 16), 10);
        split.PerShareEvidence = StockSplitPerShareEvidence.Unmoved;
        split.PerShareEvidenceAsOf = new(2024, 3, 1);
        Judge(facts, [split], asOf: new(2024, 2, 29)).ArithmeticValue.Should().Be(-1.55m);
        var later = Judge(facts, [split], asOf: new(2024, 3, 1));
        later.Findings.Single().Outcome.Should().Be(SplitBasisOutcome.Reflected);
        later.ArithmeticValue.Should().BeNull();
        later.Restatement.Value.Should().Be(-1.55m);
    }

    private SplitBasisFact[] OrdinaryPair()
    {
        DateOnly start = new(2022, 1, 1),
            end = new(2022, 12, 31);
        return
        [
            .. Filing(start, end, "first", new(2023, 2, 10), 6.92m, 100, 692),
            .. Filing(start, end, "second", new(2024, 2, 10), 1.73m, 400, 692),
        ];
    }

    private static StockSplit[] OrdinaryEvents() =>
        [Split(new(2023, 6, 1), 1, 4), Split(new(2026, 6, 1), 1, 10)];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Evaluate_ExplainedOrdinaryMove_MissingProofPreservesFilingBasis(bool generic)
    {
        var facts = OrdinaryPair();
        if (generic)
            foreach (var i in new[] { 2, 5 })
                facts[i] = facts[i] with { Tag = "NetIncomeLoss" };
        else
            facts = facts.Select(f => f with { Decimals = null }).ToArray();
        var eps = Judge(facts, OrdinaryEvents());
        eps.ArithmeticValue.Should().Be(0.173m);
        eps.Findings.Should().BeEmpty();
        var count = Judge(facts, OrdinaryEvents(), 4);
        count.ArithmeticValue.Should().Be(4000);
        count.Findings.Should().BeEmpty();
        facts[4] = facts[4] with { Value = 4000 };
        Refused(Judge(facts, OrdinaryEvents()));
        Refused(Judge(facts, OrdinaryEvents(), 4));
    }

    [Fact]
    public void Evaluate_UnpairedOrdinaryComparatives_ApplyOnlySubsequentSplits()
    {
        var facts = OrdinaryPair();
        Judge([facts[0], facts[3]], OrdinaryEvents(), 1).ArithmeticValue.Should().Be(0.173m);
        Judge([facts[1], facts[4]], OrdinaryEvents(), 1).ArithmeticValue.Should().Be(4000);
        Judge([facts[1], facts[3], facts[4]], OrdinaryEvents(), 1)
            .ArithmeticValue.Should()
            .Be(0.173m);
        Refused(Judge([facts[1], facts[4] with { Value = 4000 }], OrdinaryEvents(), 1));
    }

    [Fact]
    public void Evaluate_ConflictingNeighbor_CannotRestoreUniqueAttribution()
    {
        StockSplit[] events =
        [
            History[0],
            Split(new(2024, 5, 10), 10),
            Split(new(2024, 5, 12), 20),
        ];
        Refused(Judge(Shineco(), events, asOf: new(2024, 3, 1)));
        Refused(Judge(Shineco(), [History[0], Split(new(2024, 5, 10), 0)], asOf: new(2024, 3, 1)));
    }

    [Fact]
    public void Evaluate_PeriodAction_IsAnAlternativeButNeverAnExtraFactor()
    {
        var facts = Shineco();
        Refused(Judge(facts, [Split(new(2022, 12, 20), 10), History[0]]));
        Refused(Judge(facts, [Split(facts[0].PeriodStart, 10), History[0]]));
        Judge(facts, [Split(new(2022, 12, 20), 3), History[0]]).ArithmeticValue.Should().Be(-1.55m);
    }

    [Fact]
    public void Evaluate_PartialPeriodHistory_DoesNotProveEarlyAdjustment()
    {
        var facts = Shineco();
        Refused(Judge(facts, historyFrom: facts[0].PeriodEnd));
        Refused(Judge(facts, historyFrom: facts[0].PeriodStart.AddDays(1)));
    }

    [Fact]
    public void Evaluate_RoundingFitsBothProducts_RefusesAfterInterveningSplit()
    {
        var facts = OrdinaryPair();
        decimal[] values = [0.03m, 5000000, 200000, 0.05m, 3000000, 200000];
        int[] precision = [2, -6, -5, 2, -6, -5];
        for (var i = 0; i < facts.Length; i++)
            facts[i] = facts[i] with { Value = values[i], Decimals = precision[i] };
        StockSplit[] events = [Split(new(2023, 6, 1), 2), Split(new(2024, 6, 1), 2, 3)];
        Refused(Judge(facts, events));
        Refused(Judge(facts, events, 4));
        Refused(Judge([facts[0], facts[3]], events, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Evaluate_ContradictoryDateOnCarriedBasis_RefusesAmendment(bool intermediate)
    {
        var facts = Shineco();
        var amendment = facts[3..]
            .Select(f => f with { FiledDate = new(2024, 2, 13), AccessionNumber = "amended" })
            .ToArray();
        amendment[0] = amendment[0] with
        {
            Statement = amendment[0].Statement with { EventDate = new(2023, 12, 1) },
        };
        SplitBasisFact[] last = intermediate
            ? facts[3..]
                .Select(f => f with { FiledDate = new(2024, 2, 14), AccessionNumber = "again" })
                .ToArray()
            : [];
        SplitBasisFact[] history = [.. facts, .. amendment, .. last];
        Refused(Judge(history, index: history.Length - 3));
        Refused(Judge(history, index: history.Length - 2));
        Judge(history, index: 3).ArithmeticValue.Should().BeApproximately(-1860m, 0.00001m);
    }
}
