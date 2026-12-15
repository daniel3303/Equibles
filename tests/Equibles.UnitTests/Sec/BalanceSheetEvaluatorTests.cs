using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

// The balance-sheet shapes the evaluator must refuse, and the true ones it must leave served. Shapes that name a filer
// are cut from its recorded filings.
public class BalanceSheetEvaluatorTests
{
    private static readonly DateOnly YearEnd = new(2023, 12, 31);

    // Solitron's quarterly reports repeat its annual report's debt a thousand-fold.
    [Fact]
    public void Evaluate_QuarterlyReportsRepeatAThousandFoldDebt_KeepsTheAnnualReportsFigure()
    {
        var cut = BalanceSheetFixtures.CompanyFacts("solitron-long-term-debt");
        // The cut leaves out total liabilities and equity, which every one of these filings states equal to its assets.
        var figures = cut.Concat(
                cut.Where(figure => figure.Tag == "Assets")
                    .Select(figure => figure with { Tag = "LiabilitiesAndStockholdersEquity" })
            )
            .ToList();

        var judgement = BalanceSheetEvaluator.Evaluate(figures);

        judgement
            .Refused.Select(verdict => verdict.Figure)
            .Should()
            .BeEquivalentTo(figures.Where(figure => figure.Value >= 1_000_000_000m));
        judgement
            .Refused.Should()
            .NotContain(verdict => verdict.Figure.Accession == "0001437749-26-018779");
    }

    [Fact]
    public void Evaluate_DebtRestatedByAnOrdinaryAmount_RefusesNothing()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. Sheet("original", YearEnd, debt: 3_765_000m),
            .. Sheet("restated", YearEnd, debt: 4_120_000m, filed: YearEnd.AddDays(200)),
        ]);

        judgement.Refused.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_InsolventFilerWithDebtFarAboveItsAssets_KeepsTheDebt()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            Sheet(
                "insolvent",
                YearEnd,
                debt: 41_422_000m,
                liabilities: 52_100_000m,
                assets: 2_166_000m
            )
        );

        judgement.Refused.Should().BeEmpty();
    }

    // Alpha Investment's 10-Q for March 31, 2024: a shell with assets of 297 states current liabilities
    // 100 above its total liabilities, a typo rather than a scale error.
    [Fact]
    public void Evaluate_LineJustAboveItsTotalLiabilities_KeepsTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            Sheet("typo", YearEnd, debt: 5_019_540m, liabilities: 5_019_440m, assets: 297m)
        );

        judgement.Refused.Should().BeEmpty();
    }

    // The filer's own liabilities total is the mis-tagged figure: the debt passes it, but stays under ten times
    // total assets, so the correct debt line is kept.
    [Fact]
    public void Evaluate_LiabilitiesTotalTaggedFarTooSmall_KeepsTheDebt()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            Sheet(
                "small-total",
                YearEnd,
                debt: 2_325_500_000m,
                liabilities: 10_800_000m,
                assets: 4_631_600_000m
            )
        );

        judgement.Refused.Should().BeEmpty();
    }

    // Atrion's FY2023 10-K tagged both totals in thousands beside lines in dollars; one earlier 10-K states the
    // comparative date's totals a thousand-fold larger, which leaves its totals untrusted at every date, not refused.
    [Fact]
    public void Evaluate_BothTotalsAThousandFoldBelowOneOtherFilings_KeepsTheLines()
    {
        var prior = YearEnd.AddYears(-1);
        var filed = YearEnd.AddDays(60);

        var judgement = BalanceSheetEvaluator.Evaluate([
            .. Sheet(
                "earlier-10k",
                prior,
                debt: 75_000_000m,
                liabilities: 25_171_000m,
                assets: 264_712_000m
            ),
            .. Sheet(
                "thousands-10k",
                prior,
                debt: 75_000_000m,
                liabilities: 25_171m,
                assets: 264_712m,
                filed: filed
            ),
            .. Sheet(
                "thousands-10k",
                YearEnd,
                debt: 25_000_000m,
                liabilities: 17_936m,
                assets: 260_825m,
                filed: filed
            ),
        ]);

        judgement.Refused.Should().NotContain(verdict => verdict.Figure.Tag == "LongTermDebt");
    }

    // With no other filing to show its totals are the mis-scaled figures, a filing whose totals are both a
    // thousand-fold low loses a correct line: the date reads no debt rather than a wrong one.
    [Fact]
    public void Evaluate_BothTotalsAThousandFoldLowAndNothingToCompare_RefusesTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            Sheet(
                "thousands-10k",
                YearEnd,
                debt: 25_000_000m,
                liabilities: 17_936m,
                assets: 260_825m
            )
        );

        judgement.Refused.Should().ContainSingle().Which.Figure.Tag.Should().Be("LongTermDebt");
    }

    // Reliability's 2020 10-K restates 2018 with the operating company it merged into; the shell's own filings state
    // that date's assets about a thousand-fold smaller, but not at the exact factor a misplaced scale leaves.
    [Fact]
    public void Evaluate_ShellRestatedAfterAReverseMerger_RefusesNothing()
    {
        var date = new DateOnly(2018, 12, 31);
        var later = new DateOnly(2020, 3, 30);

        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("Assets", "shell-10k", date, 8_098m),
            Figure("Assets", "shell-10q", date, 8_098m, filed: date.AddDays(130)),
            Figure("LiabilitiesAndStockholdersEquity", "shell-10k", date, 8_098m),
            Figure(
                "LiabilitiesAndStockholdersEquity",
                "shell-10q",
                date,
                8_098m,
                filed: date.AddDays(130)
            ),
            Figure("Assets", "merged-10k", date, 9_483_000m, filed: later),
            Figure(
                "LiabilitiesAndStockholdersEquity",
                "merged-10k",
                date,
                9_483_000m,
                filed: later
            ),
        ]);

        judgement.Refused.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_OneFilingAgainstOneAtOneDate_RefusesNeitherAndCountsTheTie()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("Assets", "first", YearEnd, 49_408_000m),
            Figure("Assets", "second", YearEnd, 49_408m, filed: YearEnd.AddDays(120)),
        ]);

        judgement.Refused.Should().BeEmpty();
        judgement
            .Suspected.Select(verdict => verdict.Rule)
            .Should()
            .OnlyContain(rule => rule == BalanceSheetRule.UnresolvedDisagreement)
            .And.NotBeEmpty();
    }

    [Fact]
    public void Evaluate_TwoFilingsOffTheSameOneAtOneDate_RefusesTheOffFiling()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("Assets", "off", YearEnd, 49_408m, filed: YearEnd.AddDays(120)),
            Figure("Assets", "annual", YearEnd, 49_408_000m),
            Figure("Assets", "restated", YearEnd, 49_408_000m, filed: YearEnd.AddDays(400)),
        ]);

        judgement.Refused.Should().ContainSingle().Which.Figure.Accession.Should().Be("off");
    }

    // NextGen's older filings tagged its intangibles in thousands and the 10-K after them in dollars: a change of
    // scale that held, not an outlier, so the filings outnumbering the 10-K refuse nothing.
    [Fact]
    public void Evaluate_LaterFilingOnTheOtherScaleThanSeveralEarlierOnes_RefusesNothing()
    {
        var intangibles = "FiniteLivedIntangibleAssetsNet";

        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure(intangibles, "thousands-q1", YearEnd, 69_213m, filed: YearEnd.AddDays(40)),
            Figure(intangibles, "thousands-q2", YearEnd, 69_213m, filed: YearEnd.AddDays(130)),
            Figure(intangibles, "thousands-q3", YearEnd, 69_213m, filed: YearEnd.AddDays(220)),
            Figure(intangibles, "dollars-10k", YearEnd, 69_213_000m, filed: YearEnd.AddDays(400)),
        ]);

        judgement.Refused.Should().BeEmpty();
        judgement
            .Suspected.Should()
            .Contain(verdict => verdict.Rule == BalanceSheetRule.UnresolvedDisagreement);
    }

    // Liberator Medical: several filings tagged a balance in thousands and several in dollars, so each side has a
    // filing agreeing with it. Group against group is a disagreement no count settles.
    [Fact]
    public void Evaluate_FilingsAgreeingOnEachSide_RefusesNeither()
    {
        var cash = "CashAndCashEquivalentsAtCarryingValue";
        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure(cash, "dollars-a", YearEnd, 12_453_000m, filed: YearEnd.AddDays(300)),
            Figure(cash, "dollars-b", YearEnd, 12_453_000m, filed: YearEnd.AddDays(400)),
            Figure(cash, "thousands-a", YearEnd, 12_453m, filed: YearEnd.AddDays(80)),
            Figure(cash, "thousands-b", YearEnd, 12_453m, filed: YearEnd.AddDays(130)),
        ]);

        judgement.Refused.Should().BeEmpty();
    }

    // Kaanapali Land: the one filing in dollars is bracketed by filings in unscaled thousands, but a later 10-K in
    // dollars contradicts one of those at another date. The anchors disagree, so the dollars filing stays.
    [Fact]
    public void Evaluate_BracketedFilingWhoseCounterpartiesALaterFilingContradicts_RefusesNothing()
    {
        var equity = "StockholdersEquity";
        var yearAfter = YearEnd.AddYears(1);

        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure(equity, "thousands-q2", YearEnd, 102_113m, filed: YearEnd.AddDays(224)),
            Figure(equity, "dollars-q3", YearEnd, 102_113_000m, filed: YearEnd.AddDays(318)),
            Figure(equity, "thousands-10k", YearEnd, 102_113m, filed: YearEnd.AddDays(454)),
            Figure("Assets", "thousands-10k", yearAfter, 132_782m, filed: YearEnd.AddDays(454)),
            Figure("Assets", "thousands-q1", yearAfter, 132_782m, filed: YearEnd.AddDays(497)),
            Figure("Assets", "dollars-10k", yearAfter, 132_782_000m, filed: YearEnd.AddDays(1824)),
        ]);

        judgement.Refused.Should().BeEmpty();
        judgement
            .Suspected.Should()
            .Contain(verdict =>
                verdict.Rule == BalanceSheetRule.UnresolvedDisagreement
                && verdict.Figure.Accession == "dollars-q3"
            );
    }

    // A blank-check company before its listing: assets of 432,208 beside a sponsor loan line of 2,500,000, and assets
    // of 809 million the next quarter. A liability above a small total is no proof the total is off, so the totals
    // stay and the line is only suspected.
    [Fact]
    public void Evaluate_ShellBeforeItsListingWithALoanAboveItsAssets_KeepsTheTotals()
    {
        var quarterEnd = new DateOnly(2020, 9, 30);

        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("Assets", "pre-listing", quarterEnd, 432_208m),
            Figure("LiabilitiesAndStockholdersEquity", "pre-listing", quarterEnd, 432_208m),
            Figure("StockholdersEquity", "pre-listing", quarterEnd, 20_208m),
            Figure("ShortTermBankLoansAndNotesPayable", "pre-listing", quarterEnd, 2_500_000m),
            Figure("Assets", "listed", quarterEnd.AddMonths(3), 809_064_800m),
        ]);

        judgement.Refused.Should().BeEmpty();
        judgement
            .Suspected.Should()
            .Contain(verdict =>
                verdict.Rule == BalanceSheetRule.UnresolvedIdentity
                && verdict.Figure.Tag == "ShortTermBankLoansAndNotesPayable"
            );
    }

    // Kopin's FY2016 10-K tags 2,729,000 as assets, with no total beside it, where the group held 19,767,889 of cash.
    [Fact]
    public void Evaluate_PartialAssetsFigureNothingVouchesFor_KeepsTheLine()
    {
        var cash = "CashAndCashEquivalentsAtCarryingValue";
        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure(cash, "annual", YearEnd, 19_767_889m),
            Figure("Assets", "annual", YearEnd, 2_729_000m),
            Figure("Assets", "quarterly", YearEnd.AddDays(-90), 101_215_000m),
        ]);

        judgement.Refused.Should().BeEmpty();
        judgement.Suspected.Should().Contain(verdict => verdict.Figure.Tag == cash);
    }

    // Cambell's 10-K tags its non-current assets of 2,625 as the total beside cash of 37,978, quarter after quarter.
    [Fact]
    public void Evaluate_NonCurrentAssetsTaggedAsTheTotal_KeepsTheCash()
    {
        var cash = "CashAndCashEquivalentsAtCarryingValue";
        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("Assets", "quarterly", YearEnd.AddDays(-92), 2_800m),
            Figure("Assets", "annual", YearEnd, 2_625m),
            Figure(cash, "annual", YearEnd, 37_978m),
        ]);

        judgement.Refused.Should().BeEmpty();
        judgement.Suspected.Should().Contain(verdict => verdict.Figure.Tag == cash);
    }

    // Gold Rock's 10-K mistypes both its totals as 52,121; another filing states 152,121, all of it cash.
    [Fact]
    public void Evaluate_BalancedTotalsAnotherFilingContradicts_KeepsTheLine()
    {
        var cash = "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalents";
        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("Assets", "annual", YearEnd, 52_121m),
            Figure("LiabilitiesAndStockholdersEquity", "annual", YearEnd, 52_121m),
            Figure(cash, "annual", YearEnd, 152_121m),
            Figure("Assets", "later", YearEnd, 152_121m, filed: YearEnd.AddDays(150)),
        ]);

        judgement.Refused.Should().BeEmpty();
        judgement.Suspected.Should().Contain(verdict => verdict.Figure.Tag == cash);
    }

    // Spirits Time wrote its inventory off at year end and left the old figure tagged beside totals that balance.
    [Fact]
    public void Evaluate_BalancedTotalsCollapsingBesideAStaleLine_KeepsTheTotals()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("Assets", "quarterly", YearEnd.AddDays(-92), 275_377m),
            Figure("Assets", "annual", YearEnd, 493m),
            Figure("LiabilitiesAndStockholdersEquity", "annual", YearEnd, 493m),
            Figure("InventoryNet", "annual", YearEnd, 275_000m),
        ]);

        judgement.Refused.Should().BeEmpty();
    }

    // AAON held 13,000 of cash beside 12,078,000 including restricted cash, in a statement in thousands: both true.
    [Fact]
    public void Evaluate_CashSpentBesideSteadyRestrictedCash_RefusesNothing()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("CashAndCashEquivalentsAtCarryingValue", "before", YearEnd, 8_385_000m),
            Figure("CashAndCashEquivalentsAtCarryingValue", "after", YearEnd.AddDays(91), 13_000m),
            Figure(
                "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalents",
                "after",
                YearEnd.AddDays(91),
                12_078_000m
            ),
        ]);

        judgement.Refused.Should().BeEmpty();
    }

    // Luvu Brands' deferred revenue of 16,965 is right: the quarter before overstated it, at more than its assets.
    [Fact]
    public void Evaluate_DropFromAFigureTheSheetCouldNotHold_KeepsTheFigure()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("DeferredRevenueCurrent", "before", YearEnd, 16_854_000m),
            Figure("DeferredRevenueCurrent", "after", YearEnd.AddDays(91), 16_965m),
            Figure("Assets", "after", YearEnd.AddDays(91), 10_246_000m),
            Figure("AccountsPayableCurrent", "after", YearEnd.AddDays(91), 2_669_000m),
            Figure("InventoryNet", "after", YearEnd.AddDays(91), 3_103_000m),
            Figure("PropertyPlantAndEquipmentNet", "after", YearEnd.AddDays(91), 1_877_000m),
        ]);

        judgement.Refused.Should().BeEmpty();
    }

    // A filing's debt a thousand-fold below the previous sheet, beside the same filing's current portion that held
    // steady: total borrowings and their current portion are different balances, so nothing names the debt off.
    [Fact]
    public void Evaluate_JumpBesideASteadyNonEquivalentBalance_RefusesNothing()
    {
        var previous = YearEnd.AddMonths(-3);

        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("LongTermDebt", "previous", previous, 416_000m),
            Figure("LongTermDebtCurrent", "previous", previous, 416_000m),
            Figure("LongTermDebt", "jump", YearEnd, 416m, filed: YearEnd.AddDays(40)),
            Figure("LongTermDebtCurrent", "jump", YearEnd, 416_000m, filed: YearEnd.AddDays(40)),
        ]);

        judgement.Refused.Should().BeEmpty();
        judgement
            .Suspected.Should()
            .Contain(verdict => verdict.Rule == BalanceSheetRule.UnprovenJump);
    }

    // A filing's cash a thousand-fold below the previous sheet, while the same filing's cash including restricted
    // cash, the same balance, held steady: the cash is the figure off.
    [Fact]
    public void Evaluate_JumpBesideASteadyEquivalentBalance_RefusesTheJump()
    {
        var previous = YearEnd.AddMonths(-3);

        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("CashAndCashEquivalentsAtCarryingValue", "previous", previous, 4_437_000m),
            Figure(
                "CashAndCashEquivalentsAtCarryingValue",
                "jump",
                YearEnd,
                4_198m,
                filed: YearEnd.AddDays(40)
            ),
            Figure(
                "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalents",
                "jump",
                YearEnd,
                4_198_000m,
                filed: YearEnd.AddDays(40)
            ),
        ]);

        judgement
            .Refused.Should()
            .ContainSingle()
            .Which.Should()
            .Match<BalanceSheetVerdict>(verdict =>
                verdict.Figure.Value == 4_198m
                && verdict.Rule == BalanceSheetRule.JumpAgainstEquivalentBalance
            );
    }

    // A later amendment states the figure right: the refusal is the mis-scaled filing's alone.
    [Fact]
    public void Evaluate_CorrectedLaterFiling_KeepsTheCorrection()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            Sheet(
                    "misscaled-10q",
                    YearEnd,
                    debt: 75_000_000_000m,
                    liabilities: 25_171_000m,
                    assets: 264_712_000m
                )
                .Concat(
                    Sheet(
                        "corrected-10qa",
                        YearEnd,
                        debt: 75_000_000m,
                        liabilities: 25_171_000m,
                        assets: 264_712_000m,
                        form: DocumentType.TenQa,
                        filed: YearEnd.AddDays(90)
                    )
                )
        );

        judgement
            .Refused.Should()
            .ContainSingle()
            .Which.Figure.Accession.Should()
            .Be("misscaled-10q");
    }

    // A reverse split restates common stock at par by the split's ratio, which can be a thousand.
    [Fact]
    public void Evaluate_CommonStockRestatedByAReverseSplit_RefusesNothing()
    {
        var common = "CommonStockValue";

        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure(common, "before-split-a", YearEnd, 140_521m),
            Figure(common, "before-split-b", YearEnd, 140_521m, filed: YearEnd.AddDays(100)),
            Figure(common, "after-split", YearEnd, 141m, filed: YearEnd.AddDays(500)),
        ]);

        judgement.Refused.Should().BeEmpty();
    }

    // Gemaxel tagged equity as a positive 3.29 million where its own lines sum to a deficit; without stated total
    // liabilities, assets less that equity understates its liabilities, and its correct current liabilities stand.
    [Fact]
    public void Evaluate_LiabilityAboveAssetsLessAWrongEquityWithoutTotalLiabilities_KeepsTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("Assets", "10q", YearEnd, 3_846_120m),
            Figure("LiabilitiesAndStockholdersEquity", "10q", YearEnd, 3_846_120m),
            Figure("StockholdersEquity", "10q", YearEnd, 3_294_118m),
            Figure("LiabilitiesCurrent", "10q", YearEnd, 4_441_262m),
        ]);

        judgement.Refused.Should().BeEmpty();
    }

    // A structured-notes issuer files a balance sheet with every pricing supplement: 1,578 filings restate the same
    // six dates. Every figure is judged against the others of its date, never every pair, so such a filer is judged in
    // seconds while the issuer is held.
    [Fact(Timeout = 20_000)]
    public async Task Evaluate_ThousandsOfFilingsRestatingOneDate_JudgesThemAll()
    {
        var figures = Enumerable
            .Range(0, 1_600)
            .SelectMany(filing =>
                new[]
                {
                    ("Assets", 100_000_000m),
                    ("Liabilities", 50_000_000m),
                    ("CashAndCashEquivalentsAtCarryingValue", 10_000_000m),
                }.SelectMany(line =>
                    Enumerable
                        .Range(0, 6)
                        .Select(quarter =>
                            Figure(
                                line.Item1,
                                $"filing-{filing}",
                                YearEnd.AddMonths(-3 * quarter),
                                line.Item2 + 1_000_000m * quarter,
                                filed: YearEnd.AddDays(filing)
                            )
                        )
                )
            )
            .Append(Figure("Assets", "off", YearEnd, 100_000m, filed: YearEnd.AddDays(800)))
            .ToList();

        var judgement = await Task.Run(() => BalanceSheetEvaluator.Evaluate(figures));

        judgement.Refused.Should().ContainSingle().Which.Figure.Accession.Should().Be("off");
    }

    [Fact]
    public void Evaluate_FiguresInAnyOrder_ReachesTheSameVerdicts()
    {
        var figures = BalanceSheetFixtures
            .CompanyFacts("universe-pharmaceuticals-balance-sheet")
            .Concat(
                BalanceSheetFixtures.FilingXbrl("universe-pharmaceuticals-6k-0001213900-26-082789")
            )
            .ToList();
        var expected = BalanceSheetEvaluator.Evaluate(figures);

        foreach (var seed in new[] { 1, 2, 3 })
        {
            var random = new Random(seed);
            var shuffled = figures.OrderBy(_ => random.Next()).ToList();

            BalanceSheetEvaluator
                .Evaluate(shuffled)
                .Should()
                .BeEquivalentTo(expected, options => options.WithStrictOrdering());
        }
    }

    private static IEnumerable<BalanceSheetFigure> Sheet(
        string accession,
        DateOnly date,
        decimal debt,
        decimal liabilities = 6_137_000m,
        decimal assets = 25_940_000m,
        DocumentType form = null,
        DateOnly? filed = null
    ) =>
        [
            Figure("LongTermDebt", accession, date, debt, form, filed),
            Figure("Liabilities", accession, date, liabilities, form, filed),
            Figure("Assets", accession, date, assets, form, filed),
            Figure("LiabilitiesAndStockholdersEquity", accession, date, assets, form, filed),
        ];

    private static BalanceSheetFigure Figure(
        string tag,
        string accession,
        DateOnly date,
        decimal value,
        DocumentType form = null,
        DateOnly? filed = null
    ) =>
        new(
            FactTaxonomy.UsGaap,
            tag,
            "USD",
            date,
            accession,
            form ?? DocumentType.TenQ,
            filed ?? date.AddDays(60),
            FinancialFactSource.CompanyFacts,
            value
        );
}
