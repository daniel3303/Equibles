using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

// The balance-sheet shapes the evaluator must refuse, and the true ones it must leave served. Shapes that name a filer
// are cut from its recorded filings.
public class BalanceSheetEvaluatorTests
{
    private static readonly DateOnly YearEnd = new(2023, 12, 31);
    private const string Cash = "CashAndCashEquivalentsAtCarryingValue";
    private const string CashWithRestricted =
        "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalents";

    // Solitron's quarterly reports repeat its annual report's debt a thousand-fold.
    [Fact]
    public void Evaluate_QuarterlyReportsRepeatAThousandFoldDebt_KeepsTheAnnualReportsFigure()
    {
        var cut = BalanceSheetFixtures.CompanyFacts("solitron-long-term-debt");
        // The cut leaves out equity and total liabilities and equity, which every one of these filings states.
        var figures = cut.Concat(
                cut.Where(figure => figure.Tag == "Assets")
                    .SelectMany(assets =>
                        new[]
                        {
                            assets with
                            {
                                Tag = "LiabilitiesAndStockholdersEquity",
                            },
                            assets with
                            {
                                Tag = "StockholdersEquity",
                                Value =
                                    assets.Value
                                    - cut.Single(figure =>
                                        figure.Tag == "Liabilities"
                                        && figure.Accession == assets.Accession
                                        && figure.Date == assets.Date
                                    ).Value,
                            },
                        }
                    )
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
            Vouched(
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
            Vouched("typo", YearEnd, debt: 5_019_540m, liabilities: 5_019_440m, assets: 297m)
        );

        judgement.Refused.Should().BeEmpty();
    }

    // The filer's own liabilities total is the mis-tagged figure: the debt passes it, but stays under ten times
    // total assets, so the correct debt line is kept.
    [Fact]
    public void Evaluate_LiabilitiesTotalTaggedFarTooSmall_KeepsTheDebt()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            Vouched(
                    "small-total",
                    YearEnd,
                    debt: 2_325_500_000m,
                    liabilities: 10_800_000m,
                    assets: 4_631_600_000m
                )
                .Select(figure =>
                    figure.Tag == "StockholdersEquity"
                        ? figure with
                        {
                            Value = 1_200_000_000m,
                        }
                        : figure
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

    // Nothing shows whether the line or the totals of a filing that stands alone are off, so both stay.
    [Fact]
    public void Evaluate_BothTotalsAThousandFoldLowAndNothingToCompare_OnlySuspectsTheLine()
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

        judgement.Refused.Should().BeEmpty();
        judgement
            .Suspected.Should()
            .ContainSingle()
            .Which.Should()
            .Match<BalanceSheetVerdict>(verdict =>
                verdict.Figure.Tag == "LongTermDebt"
                && verdict.Rule == BalanceSheetRule.UnresolvedIdentity
            );
    }

    // KNOWN LIMIT, accepted: a filer that tags its totals a thousand-fold low in every filing vouches for itself, so
    // its one note line in dollars is refused though it is right. Nothing in the facts tells this filer from one whose
    // note is off; if this test starts failing because the line survives, the limit is gone.
    [Fact]
    public void Evaluate_EveryFilingsTotalsAThousandFoldLowBesideACorrectLine_KnownLimitRefusesTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            Vouched(
                "thousands-10k",
                YearEnd,
                debt: 25_000_000m,
                liabilities: 17_936m,
                assets: 260_825m
            )
        );

        judgement.Refused.Should().ContainSingle().Which.Figure.Tag.Should().Be("LongTermDebt");
    }

    [Fact]
    public void Evaluate_LineFarAboveTotalsAnotherFilingRestates_RefusesTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            Vouched("off-note", YearEnd, debt: 3_684_000_000m)
        );

        judgement
            .Refused.Should()
            .ContainSingle()
            .Which.Should()
            .Match<BalanceSheetVerdict>(verdict =>
                verdict.Figure.Value == 3_684_000_000m
                && verdict.Rule == BalanceSheetRule.LineAboveOwnTotal
            );
    }

    [Theory]
    [InlineData("10-KT")]
    [InlineData("10-QT")]
    public void Evaluate_TransitionAmendment_KeepsTheVerdictFromBeforeFormRecognition(string form)
    {
        var previous = RestatedTotals(DocumentType.Other, DocumentType.Other);
        var current = RestatedTotals(
            DocumentType.FromDisplayName(form),
            DocumentType.FromDisplayName(form + "/A")
        );

        var refused = previous.Refused.Should().ContainSingle().Which;
        refused.Rule.Should().Be(BalanceSheetRule.LineAboveOwnTotal);
        refused.Figure.Tag.Should().Be("LongTermDebt");
        current.Suspected.Should().BeEmpty();
        var actual = current.Refused.Should().ContainSingle().Which;
        actual.Rule.Should().Be(refused.Rule);
        actual.Figure.Tag.Should().Be(refused.Figure.Tag);
        actual.Figure.Value.Should().Be(refused.Figure.Value);
        actual.Figure.Form.DisplayName.Should().Be(form);
    }

    // An amendment repeats its report's tagging, so it vouches for nothing.
    [Theory]
    [InlineData("10-Q")]
    [InlineData("10-K")]
    [InlineData("20-F")]
    public void Evaluate_LineFarAboveTotalsOnlyTheReportsAmendmentRestates_OnlySuspectsTheLine(
        string form
    )
    {
        var judgement = RestatedTotals(
            DocumentType.FromDisplayName(form),
            DocumentType.FromDisplayName(form + "/A")
        );

        judgement.Refused.Should().BeEmpty();
        judgement.Suspected.Should().ContainSingle().Which.Figure.Tag.Should().Be("LongTermDebt");
    }

    private static BalanceSheetJudgement RestatedTotals(
        DocumentType form,
        DocumentType amendment
    ) =>
        BalanceSheetEvaluator.Evaluate([
            .. Sheet("report", YearEnd, debt: 3_684_000_000m, form: form),
            .. Sheet(
                    "amendment",
                    YearEnd,
                    debt: 0,
                    form: amendment,
                    filed: YearEnd.AddDays(90)
                )
                .Skip(1),
        ]);

    // The filing's totals for one date are vouched for, but those of another date are a thousand-fold off another
    // filing's: which of its dates is on scale is open, so its lines stay.
    [Fact]
    public void Evaluate_LineAboveTotalsOfAFilingOffScaleAtAnotherDate_OnlySuspectsTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. Vouched("10k", YearEnd, debt: 3_684_000_000m),
            Figure("Assets", "10k", YearEnd.AddYears(-1), 24_000m, filed: YearEnd.AddDays(60)),
            Figure("Assets", "earlier-10k", YearEnd.AddYears(-1), 24_000_000m),
        ]);

        judgement.Refused.Should().BeEmpty();
        judgement.Suspected.Should().Contain(verdict => verdict.Figure.Tag == "LongTermDebt");
    }

    // The neighbouring sheets put the totals a thousand-fold low, so the line may be the figure that is right.
    [Fact]
    public void Evaluate_LineAboveTotalsTheirNeighboursPutOffScale_OnlySuspectsTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. Vouched(
                "thousands-10k",
                YearEnd,
                debt: 25_000_000m,
                liabilities: 17_936m,
                assets: 260_825m
            ),
            Figure("Assets", "earlier-10q", YearEnd.AddDays(-92), 255_000_000m),
        ]);

        judgement.Refused.Should().NotContain(verdict => verdict.Figure.Tag == "LongTermDebt");
    }

    // Total liabilities and equity mistagged a thousand-fold low names itself alone: equity of 500, down from 500,000,
    // is the identity's own remainder and stays.
    [Fact]
    public void Evaluate_CombinedTotalAThousandFoldLow_KeepsTheEquityItsFactorWouldAlsoFit()
    {
        var previous = YearEnd.AddMonths(-3);

        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("Assets", "previous", previous, 1_000_000m),
            Figure("LiabilitiesAndStockholdersEquity", "previous", previous, 1_000_000m),
            Figure("StockholdersEquity", "previous", previous, 500_000m),
            Figure("Assets", "mistagged", YearEnd, 1_000_000m),
            Figure("Liabilities", "mistagged", YearEnd, 999_500m),
            Figure("StockholdersEquity", "mistagged", YearEnd, 500m),
            Figure("LiabilitiesAndStockholdersEquity", "mistagged", YearEnd, 1_000m),
        ]);

        judgement
            .Refused.Should()
            .ContainSingle()
            .Which.Figure.Tag.Should()
            .Be("LiabilitiesAndStockholdersEquity");
        judgement
            .Suspected.Should()
            .Contain(verdict =>
                verdict.Figure.Value == 500m && verdict.Rule == BalanceSheetRule.UnprovenJump
            );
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

    // CoinShares' annual report states the shell it was listed as, and quotes the 1,000,000,000 of debt that ends its
    // emerging-growth status; its later reports state the date as the merged group. The group's totals leave room for
    // that debt, and say nothing about the shell's. Totals of which one alone is apart, that do not balance, that sit
    // near a scale factor away, or whose equity only crossed zero may still be the one company's: the line stays.
    [Theory]
    [InlineData(5_382_278_000, 4_905_311_000, 476_967_000, true)]
    [InlineData(5_382_278_000, 61_832_000, -1_410_000, false)]
    [InlineData(5_382_278_000, 4_905_311_000, 100_000_000, false)]
    [InlineData(42_295_400_000, 43_282_400_000, -987_000_000, false)]
    [InlineData(5_382_278_000, 5_380_868_000, 1_410_000, false)]
    [InlineData(5_382_278_000, 5_382_278_000, 0, false)]
    public void Evaluate_AnotherCompanysTotalsLeaveRoomForTheLine_RefusesItOnlyWhenTheWholeSheetIsAnothers(
        decimal assets,
        decimal liabilities,
        decimal equity,
        bool refused
    )
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. ShellBesideItsGroup(assets, liabilities, equity),
        ]);

        IsShellDebtRefused(judgement).Should().Be(refused);
    }

    // A column repeated under a wrong date is confirmed by every filing that copies it, so one of the filings that
    // agree must have the date as its own sheet.
    [Theory]
    [InlineData(new string[0], true)]
    [InlineData(new[] { "annual" }, true)]
    [InlineData(new[] { "registration" }, true)]
    [InlineData(new[] { "annual", "registration" }, false)]
    public void Evaluate_SheetBesideAnotherCompanys_RefusesTheLineOnlyWhenAFilingHasItAsItsOwn(
        string[] comparativeIn,
        bool refused
    )
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. ShellBesideItsGroup(),
            .. comparativeIn.Select(accession =>
                Figure(
                    "Assets",
                    accession,
                    YearEnd.AddDays(90),
                    61_000_000m,
                    filed: YearEnd.AddDays(120)
                )
            ),
        ]);

        IsShellDebtRefused(judgement).Should().Be(refused);
    }

    // U.S. Gold's report and the annual report of the company it merged into state the same borrowings as two
    // concepts: the other company's totals then bear on the line after all.
    [Theory]
    [InlineData("NotesPayable", 1_000_000_000, false)]
    [InlineData("NotesPayable", 40_000_000, true)]
    [InlineData("CashAndCashEquivalentsAtCarryingValue", 1_000_000_000, true)]
    public void Evaluate_LineBesideAnotherCompanysSheet_KeepsItWhenThatSheetStatesItToo(
        string tag,
        decimal value,
        bool refused
    )
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. ShellBesideItsGroup(),
            Figure(tag, "group", YearEnd, value, filed: YearEnd.AddDays(200)),
        ]);

        IsShellDebtRefused(judgement).Should().Be(refused);
    }

    // Total assets stated alike vouch for the sheet's scale, but only a whole sheet stated alike shows that two
    // companies report the date.
    [Fact]
    public void Evaluate_SheetBesideAnotherCompanysThatNoFilingConfirmsWhole_OnlySuspectsTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            ShellBesideItsGroup()
                .Where(figure => figure.Accession != "registration" || figure.Tag == "Assets")
        );

        IsShellDebtRefused(judgement).Should().BeFalse();
        judgement.Suspected.Should().Contain(verdict => verdict.Figure.Tag == "ConvertibleDebt");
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

    // Filings before and after it state another scale, but nothing inside the filing says it is the one off.
    [Fact]
    public void Evaluate_BracketedFilingNothingInsideContradicts_OnlySuspectsIt()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(Bracketed());

        judgement.Refused.Should().BeEmpty();
        judgement
            .Suspected.Should()
            .Contain(verdict =>
                verdict.Figure.Accession == "off"
                && verdict.Rule == BalanceSheetRule.UnresolvedDisagreement
            );
    }

    [Fact]
    public void Evaluate_BracketedFilingWhoseOwnIdentityGivesTheOthersFigure_RefusesIt()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            Bracketed(("Liabilities", 30_000_000m), ("StockholdersEquity", 19_408_000m))
        );

        judgement
            .Refused.Should()
            .ContainSingle()
            .Which.Should()
            .Match<BalanceSheetVerdict>(verdict =>
                verdict.Figure.Accession == "off"
                && verdict.Rule == BalanceSheetRule.TotalAgainstOtherFilings
            );
    }

    // Parent equity completes the identity only with the minority interest beside it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Evaluate_BracketedFilingWithAMinorityInterest_RefusesItOnlyWhenTheInterestIsStated(
        bool stated
    )
    {
        (string, decimal)[] sheet =
        [
            ("Liabilities", 28_000_000m),
            ("StockholdersEquity", 19_408_000m),
        ];

        var judgement = BalanceSheetEvaluator.Evaluate(
            Bracketed(stated ? [.. sheet, ("MinorityInterest", 2_000_000m)] : sheet)
        );

        judgement.Refused.Should().HaveCount(stated ? 1 : 0);
    }

    // Cash of 9,000,000 cannot stand beside assets of 49,408, and two other filings state that cash alike.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Evaluate_BracketedFilingWithALineAboveIt_RefusesItOnlyWhenOtherFilingsRepeatTheLine(
        bool repeated
    )
    {
        var cash = "CashAndCashEquivalentsAtCarryingValue";
        var figures = Bracketed((cash, 9_000_000m)).ToList();
        if (repeated)
            figures.AddRange([
                Figure(cash, "annual", YearEnd, 9_000_000m),
                Figure(cash, "restated", YearEnd, 9_000_000m, filed: YearEnd.AddDays(400)),
            ]);

        var judgement = BalanceSheetEvaluator.Evaluate(figures);

        judgement.Refused.Should().HaveCount(repeated ? 1 : 0);
        judgement.Refused.Should().OnlyContain(verdict => verdict.Figure.Value == 49_408m);
    }

    // A report and its amendment around the filing are one witness at one date.
    [Fact]
    public void Evaluate_BracketedOnlyByAReportAndItsAmendment_RefusesNothing()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. Bracketed(("Liabilities", 30_000_000m), ("StockholdersEquity", 19_408_000m))
                .Where(figure => figure.Accession != "restated"),
            Figure(
                "Assets",
                "annual-amended",
                YearEnd,
                49_408_000m,
                DocumentType.TenQa,
                YearEnd.AddDays(400)
            ),
        ]);

        judgement.Refused.Should().BeEmpty();
    }

    // Once its totals show the filing off by a factor, its lines off by the same factor go too, against another
    // filing's figure or the previous sheet's. A third filing stating one of them alike contests the filing's lines,
    // which its known factor does not settle.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Evaluate_LinesOfAFilingItsTotalsShowedOff_RefusesThemUnlessAnotherFilingSecondsOne(
        bool seconded
    )
    {
        var cash = "CashAndCashEquivalentsAtCarryingValue";
        var filed = YearEnd.AddDays(120);
        var figures = Bracketed(("Liabilities", 30_000_000m), ("StockholdersEquity", 19_408_000m))
            .Concat([
                Figure(cash, "annual", YearEnd, 9_000_000m),
                Figure(cash, "off", YearEnd, 9_000m, filed: filed),
                Figure(cash, "off", YearEnd.AddMonths(3), 8_700m, filed: filed),
            ])
            .ToList();
        if (seconded)
            figures.Add(Figure(cash, "seconding", YearEnd, 9_000m, filed: YearEnd.AddDays(200)));

        var judgement = BalanceSheetEvaluator.Evaluate(figures);

        var total = ("Assets", 49_408m, BalanceSheetRule.TotalAgainstOtherFilings);
        judgement
            .Refused.Select(verdict => (verdict.Figure.Tag, verdict.Figure.Value, verdict.Rule))
            .Should()
            .BeEquivalentTo(
                seconded
                    ? [total]
                    : new[]
                    {
                        total,
                        (cash, 9_000m, BalanceSheetRule.LineAgainstOtherFilings),
                        (cash, 8_700m, BalanceSheetRule.JumpInMisscaledFiling),
                    }
            );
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
    // cash, the same balance, held steady. The cash is the figure off only where a third filing bears the previous
    // sheet's scale out, at its date or the sheet before it, and none contradicts it there.
    [Theory]
    [InlineData(null, null, null, false)]
    [InlineData(-3, 4_437_000, null, true)]
    [InlineData(-3, 4_800_000, null, false)]
    [InlineData(-6, 4_800_000, null, true)]
    [InlineData(-6, 9_900_000, null, false)]
    [InlineData(-18, 4_800_000, null, false)]
    [InlineData(-3, 4_437_000, 4_800, false)]
    public void Evaluate_JumpBesideASteadyEquivalentBalance_RefusesItOnlyWithAThirdFilingsSupport(
        int? thirdMonth,
        int? thirdCash,
        int? contradictingCash,
        bool refuses
    )
    {
        var figures = new List<BalanceSheetFigure>
        {
            Figure(Cash, "previous", YearEnd.AddMonths(-3), 4_437_000m),
            Figure(Cash, "jump", YearEnd, 4_198m, filed: YearEnd.AddDays(40)),
            Figure(CashWithRestricted, "jump", YearEnd, 4_198_000m, filed: YearEnd.AddDays(40)),
        };
        if (thirdMonth is { } month)
            figures.Add(
                Figure(
                    Cash,
                    "third",
                    YearEnd.AddMonths(month),
                    thirdCash.Value,
                    filed: YearEnd.AddDays(-100)
                )
            );
        if (contradictingCash is { } contradicting)
            figures.Add(
                Figure(
                    Cash,
                    "contradicting",
                    YearEnd.AddMonths(-6),
                    contradicting,
                    filed: YearEnd.AddDays(130)
                )
            );

        var judgement = BalanceSheetEvaluator.Evaluate(figures);

        judgement
            .Refused.Select(verdict => (verdict.Figure.Value, verdict.Rule))
            .Should()
            .BeEquivalentTo(
                refuses ? new[] { (4_198m, BalanceSheetRule.JumpAgainstEquivalentBalance) } : []
            );
        if (!refuses)
            judgement
                .Suspected.Should()
                .Contain(verdict =>
                    verdict.Figure.Value == 4_198m && verdict.Rule == BalanceSheetRule.UnprovenJump
                );
    }

    // The previous sheet's cash and this sheet's other cash balance are both a thousand-fold low, so the right figure
    // looks like the jump, however many earlier filings were low too.
    [Theory]
    [InlineData(Cash, CashWithRestricted, false)]
    [InlineData(Cash, CashWithRestricted, true)]
    [InlineData(CashWithRestricted, Cash, false)]
    [InlineData(CashWithRestricted, Cash, true)]
    public void Evaluate_CashRisingAThousandFoldWithinTotalAssets_OnlySuspectsIt(
        string right,
        string low,
        bool secondLowFiling
    )
    {
        var date = new DateOnly(2024, 12, 31);
        var previous = new DateOnly(2024, 9, 30);
        var earlier = new DateOnly(2024, 6, 30);
        var figures = new List<BalanceSheetFigure>
        {
            Figure("Assets", "10q", previous, 24_000_000m),
            Figure(right, "10q", previous, 4_800m),
            Figure("Assets", "10k", date, 25_000_000m, DocumentType.TenK),
            Figure(right, "10k", date, 5_000_000m, DocumentType.TenK),
            Figure(low, "10k", date, 5_000m, DocumentType.TenK),
        };
        if (secondLowFiling)
            figures.Add(Figure(right, "earlier-10q", earlier, 4_700m));

        var judgement = BalanceSheetEvaluator.Evaluate(figures);

        judgement.Refused.Should().BeEmpty();
        judgement
            .Suspected.Should()
            .Contain(verdict =>
                verdict.Figure.Value == 5_000_000m && verdict.Rule == BalanceSheetRule.UnprovenJump
            );
    }

    // The 2024 column is tagged a thousand-fold low after assets that grew two and a half times, a gap of 400 that no
    // scale factor explains: cash of the prior assets' size may be the figure that is right.
    [Theory]
    [InlineData(20_000_000, false)]
    [InlineData(60_000_000, true)]
    public void Evaluate_LineAboveTotalsFarBelowTwoFilingsPriorAssets_RefusesItOnlyBeyondThoseAssets(
        int cash,
        bool refuses
    )
    {
        var date = new DateOnly(2024, 12, 31);
        var prior = new DateOnly(2023, 12, 31);

        var judgement = BalanceSheetEvaluator.Evaluate([
            Figure("Assets", "10k-2023", prior, 24_000_000m, DocumentType.TenK),
            Figure("Assets", "10k-2024", prior, 24_000_000m, DocumentType.TenK, date.AddDays(60)),
            Figure("Assets", "10k-2024", date, 60_000m, DocumentType.TenK),
            Figure("Liabilities", "10k-2024", date, 18_000m, DocumentType.TenK),
            Figure("StockholdersEquity", "10k-2024", date, 42_000m, DocumentType.TenK),
            Figure(Cash, "10k-2024", date, cash, DocumentType.TenK),
        ]);

        judgement
            .Refused.Select(verdict => verdict.Figure.Value)
            .Should()
            .BeEquivalentTo(refuses ? new decimal[] { cash } : []);
        if (!refuses)
            judgement
                .Suspected.Should()
                .Contain(verdict =>
                    verdict.Figure.Tag == Cash
                    && verdict.Rule == BalanceSheetRule.UnresolvedIdentity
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
                .Concat(
                    Sheet(
                            "next-10q",
                            YearEnd,
                            debt: 0,
                            liabilities: 25_171_000m,
                            assets: 264_712_000m,
                            filed: YearEnd.AddDays(150)
                        )
                        .Skip(1)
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
            Figure("Assets", "later", YearEnd, 3_846_120m, filed: YearEnd.AddDays(150)),
            Figure("StockholdersEquity", "later", YearEnd, 3_294_118m, filed: YearEnd.AddDays(150)),
        ]);

        judgement.Refused.Should().BeEmpty();
    }

    // Total liabilities and equity bound a liability line between them. A sheet that states one alone leaves its line
    // served, another filing restating that one included: filings copy a mistagged equity.
    [Theory]
    [InlineData("Liabilities")]
    [InlineData("StockholdersEquity")]
    [InlineData(null)]
    public void Evaluate_LiabilityFarAboveItsBound_RefusesItOnlyWhenTheSheetStatesBothTotals(
        string unstated
    )
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            Vouched("off-note", YearEnd, debt: 3_684_000_000m)
                .Where(figure => figure.Tag != unstated)
        );

        judgement.Refused.Should().HaveCount(unstated == null ? 1 : 0);
        (unstated == null ? judgement.Refused : judgement.Suspected)
            .Should()
            .ContainSingle()
            .Which.Figure.Tag.Should()
            .Be("LongTermDebt");
    }

    // A filing that contradicts the sheet's totals vetoes the refusal only while what it states leaves the line
    // possible: liabilities of 900 million do, 20 million do not, nor do assets of 80 million stated alone.
    [Theory]
    [InlineData(900_000_000, 910_000_000, true, false)]
    [InlineData(20_000_000, 80_000_000, true, true)]
    [InlineData(20_000_000, 80_000_000, false, true)]
    public void Evaluate_TotalsAnotherFilingContradicts_RefusesOnlyALineAboveEveryVersion(
        int liabilities,
        int assets,
        bool whole,
        bool refused
    )
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. Vouched("off-note", YearEnd, debt: 3_684_000_000m),
            .. Sheet(
                    "restated",
                    YearEnd,
                    debt: 0,
                    liabilities: liabilities,
                    assets: assets,
                    filed: YearEnd.AddDays(400)
                )
                .Where(figure => whole || figure.Tag == "Assets"),
        ]);

        judgement.Refused.Should().HaveCount(refused ? 1 : 0);
        judgement
            .Suspected.Any(verdict => verdict.Figure.Tag == "LongTermDebt")
            .Should()
            .Be(!refused);
    }

    // A later filing often restates a date's equity alone. A deficit that leaves room for the line keeps it served; one
    // that does not still leaves it above every bound.
    [Theory]
    [InlineData(-3_700_000_000, false)]
    [InlineData(-30_000_000, true)]
    public void Evaluate_EquityAloneRestatedLower_RefusesOnlyALineAboveAssetsLessIt(
        long equity,
        bool refused
    )
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. Vouched("off-note", YearEnd, debt: 3_684_000_000m),
            Figure("StockholdersEquity", "restated", YearEnd, equity, filed: YearEnd.AddDays(400)),
        ]);

        judgement.Refused.Should().HaveCount(refused ? 1 : 0);
        judgement
            .Suspected.Any(verdict => verdict.Figure.Tag == "LongTermDebt")
            .Should()
            .Be(!refused);
    }

    // The same veto in another currency is no contradiction: the two sheets are never compared.
    [Fact]
    public void Evaluate_OtherCurrencysTotalsAboveTheLine_RefusesTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. Vouched("off-note", YearEnd, debt: 3_684_000_000m),
            .. Sheet(
                    "yen",
                    YearEnd,
                    debt: 0,
                    liabilities: 900_000_000m,
                    assets: 3_800_000_000m,
                    filed: YearEnd.AddDays(400)
                )
                .Select(figure => figure with { Unit = "JPY" }),
        ]);

        judgement.Refused.Should().ContainSingle().Which.Figure.Tag.Should().Be("LongTermDebt");
    }

    // Equity crossing zero moves a thousand-fold between two sheets in truth. The warning is disregarded only while
    // liabilities and equity add up to steady assets and no other filing's equity spoils that sum.
    [Theory]
    [InlineData("StockholdersEquity", null, true)]
    [InlineData("StockholdersEquity", 21_000_000, false)]
    [InlineData("Assets", null, false)]
    public void Evaluate_TotalANeighbourPutsOffScale_RefusesTheLineOnlyWhenTheIdentityHoldsIt(
        string warned,
        int? competing,
        bool refused
    )
    {
        List<BalanceSheetFigure> figures =
        [
            .. Vouched("off-note", YearEnd, debt: 3_684_000_000m),
            Figure(warned, "earlier", YearEnd.AddDays(-92), warned == "Assets" ? 25_940m : 19_803m),
        ];
        if (competing is { } equity)
            figures.Add(
                Figure(
                    "StockholdersEquity",
                    "competing",
                    YearEnd,
                    equity,
                    filed: YearEnd.AddDays(400)
                )
            );

        var judgement = BalanceSheetEvaluator.Evaluate(figures);

        judgement.Refused.Any(verdict => verdict.Figure.Tag == "LongTermDebt").Should().Be(refused);
    }

    // Four times the liabilities of a sheet whose identity gives them exactly, and over ten times its assets: below the
    // five-fold limit, refused. Liabilities the identity does not bear out, a line under ten times the assets, a fill,
    // which the import never judged, and a filing restating larger assets each leave it served.
    [Theory]
    [InlineData(6_000_000, 100_000, FinancialFactSource.CompanyFacts, null, true)]
    [InlineData(6_500_000, 100_000, FinancialFactSource.CompanyFacts, null, false)]
    [InlineData(6_000_000, 2_500_000, FinancialFactSource.CompanyFacts, null, false)]
    [InlineData(6_000_000, 100_000, FinancialFactSource.FilingXbrl, null, false)]
    [InlineData(6_000_000, 100_000, FinancialFactSource.CompanyFacts, 180_000, true)]
    [InlineData(6_000_000, 1_500_000, FinancialFactSource.CompanyFacts, 2_900_000, false)]
    public void Evaluate_LineBetweenTwoAndFiveTimesItsLiabilities_RefusesItOnlyWhenTheIdentityGivesThem(
        int owed,
        int assets,
        FinancialFactSource source,
        int? restatedAssets,
        bool refused
    )
    {
        List<BalanceSheetFigure> figures =
        [
            Figure("LongTermDebt", "off-note", YearEnd, 24_000_000m),
            Figure("Liabilities", "off-note", YearEnd, owed),
            Figure("Assets", "off-note", YearEnd, assets),
            Figure("LiabilitiesAndStockholdersEquity", "off-note", YearEnd, assets),
            Figure("StockholdersEquity", "off-note", YearEnd, assets - 6_000_000m),
            Figure("Assets", "later", YearEnd, assets, filed: YearEnd.AddDays(150)),
        ];
        if (restatedAssets is { } restated)
            figures.Add(
                Figure("Assets", "restated", YearEnd, restated, filed: YearEnd.AddDays(400))
            );

        var judgement = BalanceSheetEvaluator.Evaluate(
            figures.Select(figure => figure with { Source = source })
        );

        judgement.Refused.Should().HaveCount(refused ? 1 : 0);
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
            .Append(
                Figure(
                    "CashAndCashEquivalentsAtCarryingValue",
                    "off",
                    YearEnd,
                    10_000_000m,
                    filed: YearEnd.AddDays(800)
                )
            )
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

    private static bool IsShellDebtRefused(BalanceSheetJudgement judgement) =>
        judgement.Refused.Any(verdict =>
            verdict.Figure.Tag == "ConvertibleDebt"
            && verdict.Rule == BalanceSheetRule.LineAboveOwnTotal
        );

    // CoinShares at 2025-12-31: the shell's annual report, a registration restating it, and the merged group's report.
    private static IEnumerable<BalanceSheetFigure> ShellBesideItsGroup(
        decimal assets = 5_382_278_000m,
        decimal liabilities = 4_905_311_000m,
        decimal equity = 476_967_000m
    )
    {
        return
        [
            Figure("ConvertibleDebt", "annual", YearEnd, 1_000_000_000m),
            .. Totals("annual", 60_422_000m, 61_832_000m, -1_410_000m, filedAfter: 60),
            .. Totals("registration", 60_422_000m, 61_832_000m, -1_410_000m, filedAfter: 120),
            .. Totals("group", assets, liabilities, equity, filedAfter: 200),
        ];

        static IEnumerable<BalanceSheetFigure> Totals(
            string accession,
            decimal assets,
            decimal liabilities,
            decimal equity,
            int filedAfter
        ) =>
            new[]
            {
                ("Assets", assets),
                ("Liabilities", liabilities),
                ("StockholdersEquity", equity),
            }.Select(total =>
                Figure(
                    total.Item1,
                    accession,
                    YearEnd,
                    total.Item2,
                    filed: YearEnd.AddDays(filedAfter)
                )
            );
    }

    // The sheet, and a later filing restating its totals alone.
    private static IEnumerable<BalanceSheetFigure> Vouched(
        string accession,
        DateOnly date,
        decimal debt,
        decimal liabilities = 6_137_000m,
        decimal assets = 25_940_000m
    ) =>
        [
            .. Sheet(accession, date, debt, liabilities, assets),
            .. Sheet("later-10q", date, 0, liabilities, assets, filed: date.AddDays(150)).Skip(1),
        ];

    // Total assets a thousand-fold low in one filing, with its other lines, between two filings that agree on them.
    private static IEnumerable<BalanceSheetFigure> Bracketed(
        params (string Tag, decimal Value)[] lines
    ) =>
        [
            Figure("Assets", "annual", YearEnd, 49_408_000m),
            Figure("Assets", "off", YearEnd, 49_408m, filed: YearEnd.AddDays(120)),
            Figure("Assets", "restated", YearEnd, 49_408_000m, filed: YearEnd.AddDays(400)),
            .. lines.Select(line =>
                Figure(line.Tag, "off", YearEnd, line.Value, filed: YearEnd.AddDays(120))
            ),
        ];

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
            Figure("StockholdersEquity", accession, date, assets - liabilities, form, filed),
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
