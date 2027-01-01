using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A bank's total read off its own statement, on the recorded filings. Every line the proof reads is then changed, renamed,
/// doubled or taken away: each of these alone has to undo it.
/// </summary>
public class BankStatedTotalsTests
{
    private const string June2022 = "0000946673-22-000012";
    private const string September2022 = "0000946673-22-000016";
    private const string June2021 = "0000946673-21-000013";
    private static readonly Guid Issuer = Guid.NewGuid();

    private readonly List<(string Tag, FinancialFact Fact)> _facts = RecordedBankQuarters.Read(
        RecordedBankStatements.Facts
    );

    private readonly List<PublishedIncomeStatement> _statements =
    [
        .. RecordedBankStatements.Read().Select(Published),
    ];

    private static PublishedIncomeStatement Published(RecordedBankStatements.Statement own) =>
        new(
            Issuer,
            own.Accession,
            own.Form,
            own.Filed,
            own.PeriodEnd,
            RecordedBankStatements.Statement.Title,
            RecordedBankStatements.Statement.Currency,
            RecordedBankStatements.Statement.Scale,
            new(Guid.NewGuid(), Issuer, own.Accession, own.Form, own.Filed, own.PeriodEnd),
            own.Payload
        );

    public BankStatedTotalsTests() => _facts.ForEach(f => f.Fact.EquityIssuerId = Issuer);

    [Theory]
    [InlineData(SecFiscalPeriod.Q4)]
    [InlineData(SecFiscalPeriod.H2)]
    public void Fill_ARequestedRemainderLosesItsSupersededReleaseYear(SecFiscalPeriod period)
    {
        AddFiling(RecordedBankStatements.YearFacts);
        _statements.Add(Published(RecordedBankStatements.Year()));
        var releaseYear = new FinancialFact
        {
            EquityIssuerId = Issuer,
            FinancialConceptId = BankTopLine.ConceptId,
            FiscalYear = 2021,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(2021, 1, 1),
            PeriodEnd = new DateOnly(2021, 12, 31),
            Form = DocumentType.EightK,
            AccessionNumber = "0000000001-23-000002",
            FiledDate = new DateOnly(2023, 2, 21),
            Value = 474_000_000m,
            Unit = "USD",
        };
        var remainder = new FinancialFact
        {
            EquityIssuerId = Issuer,
            FinancialConceptId = BankTopLine.ConceptId,
            FiscalYear = 2021,
            FiscalPeriod = period,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(2021, period == SecFiscalPeriod.Q4 ? 10 : 7, 1),
            PeriodEnd = releaseYear.PeriodEnd,
            Value = 26_697_000m,
            Unit = "USD",
            WorkedOutFrom = [releaseYear],
        };
        List<FinancialFact> baseline = [releaseYear, remainder];
        var scope = BankStatedTotals.ScopeWithInputs(
            baseline,
            f => f.FiscalPeriod == period,
            false
        );
        var printed = BankStatedCandidates
            .Of([BankSumProof.Of(_facts)], scope)
            .Closing(_facts.Where(f => f.Tag == BankStatedTotals.TotalTag).Select(f => f.Fact))
            .Prove(_statements);
        var filled = printed.Fill(baseline);

        filled.Should().ContainSingle().Which.Value.Should().Be(447_303_000m);
        BankStatedTotals.KeepingInputs(baseline, filled)(remainder).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ComponentProof_ReadsASeparatelyPrintedImpairmentWithoutInventingAResidual(
        bool named
    )
    {
        const string impairmentTag =
            "ImpairedAssetsToBeDisposedOfByMethodOtherThanSaleAmountOfImpairmentLoss";
        var facts = RecordedBankQuarters.Read(
            "0000000001-12-000001 10-K 2012-02-29 2009-01-01 2009-12-31 2009 FY "
                + "NII=61843 NONII=824 ALT=33393 GROSS=102105 IE=40262 AFTER=36122 PROV=25721 COST=58682 TAX=-1064 NI=4190"
        );
        facts.ForEach(f => f.Fact.EquityIssuerId = Issuer);
        var part = facts.Single(f => f.Tag == "NoninterestIncome").Fact;
        var impairment = part.Restamped(2009, SecFiscalPeriod.FullYear);
        impairment.Value = -7_707_000m;
        facts.Add((impairmentTag, impairment));
        var printed = RecordedBankStatements.Read(
            $"""
            0000000001-12-000001 10-K 2012-02-29 2011-12-31 : 2009-12-31/12
            0T us-gaap:InterestAndDividendIncomeOperating | Total interest income | 102105
            0T us-gaap:InterestExpense | Total interest expense | 40262
            0T us-gaap:InterestIncomeExpenseNet | Net interest income | 61843
            0- us-gaap:ProvisionForLoanAndLeaseLosses | Provision for loan losses | 25721
            0T us-gaap:InterestIncomeExpenseAfterProvisionForLoanLoss | Net interest income after provision for loan losses | 36122
            0- us-gaap:{impairmentTag} | {(
                named ? "Net impairment losses on investment securities" : "Miscellaneous"
            )} | -7707
            0A us-gaap:NoninterestIncomeOtherAbstract | Other income: |
            1- us-gaap:NoninterestIncome | Other non-interest income | 824
            0T us-gaap:OtherIncome | Total other income | 33393
            0T us-gaap:NoninterestExpense | Total other expenses | 58682
            0- us-gaap:OperatingIncomeLoss | Income before income taxes | 3126
            """
        );

        var proof = BankSumProof.Of(facts, [Published(printed)]);
        var amount = proof.RevenueNoninterest(part)?.Value;
        amount.Should().Be(named ? 33_393_000m : null);
    }

    private List<FinancialFact> Shown(
        bool original = false,
        DateOnly? knownOn = null,
        DocumentType form = null,
        List<FinancialFact> selected = null
    )
    {
        var facts = _facts.FindAll(f => knownOn == null || f.Fact.FiledDate <= knownOn);
        return BankStatedCandidates
            .Of([BankSumProof.Of(facts)], _ => true, original)
            .Closing(facts.Where(f => f.Tag == BankStatedTotals.TotalTag).Select(f => f.Fact))
            .Prove(_statements.Where(s => knownOn == null || s.FiledDate <= knownOn))
            .Fill(selected ?? [], original, form);
    }

    private static IEnumerable<string> Described(IEnumerable<FinancialFact> rows) =>
        rows.OrderBy(f => f.PeriodEnd)
            .Select(f =>
                $"{f.FiscalYear} {f.FiscalPeriod} {f.Value / 1000m:0} {f.FiledDate:yyyy-MM-dd}"
            );

    // The one quarter only this filing's own column states.
    private FinancialFact Quarter(int year, SecFiscalPeriod period) =>
        Shown().SingleOrDefault(f => (f.FiscalYear, f.FiscalPeriod) == (year, period));

    private PublishedIncomeStatement StatementOf(string accession) =>
        _statements.Single(s => s.AccessionNumber == accession);

    private ReportedStatementRow Line(string accession, string tag) =>
        StatementOf(accession).Payload.Rows.Single(row => row.Concept == tag);

    private FinancialFact Fact(string accession, string line, string start, string end) =>
        _facts
            .Single(f =>
                f.Tag == RecordedBankQuarters.Tags[line]
                && f.Fact.AccessionNumber == accession
                && f.Fact.PeriodStart == DateOnly.Parse(start)
                && f.Fact.PeriodEnd == DateOnly.Parse(end)
            )
            .Fact;

    private void Replace(
        string accession,
        Func<PublishedIncomeStatement, PublishedIncomeStatement> with
    )
    {
        var at = _statements.FindIndex(s => s.AccessionNumber == accession);
        _statements[at] = with(_statements[at]);
    }

    private void AddFiling(string row) =>
        _facts.AddRange(
            RecordedBankQuarters
                .Read(row)
                .Select(f =>
                {
                    f.Fact.EquityIssuerId = Issuer;
                    return f;
                })
        );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fill_AComparativeCannotBorrowTheReportsCurrentQuarterLabel(bool original)
    {
        var comparativeEnd = new DateOnly(2021, 6, 30);
        var currentEnd = new DateOnly(2022, 6, 30);
        _facts.RemoveAll(f => f.Fact.AccessionNumber == June2021);
        // Keep the current quarter's fiscal label and remove its closing total, so a wrong
        // comparative could otherwise take the empty current slot.
        var current = _facts.FindAll(f =>
            f.Tag == BankStatedTotals.TotalTag
            && f.Fact.AccessionNumber == June2022
            && f.Fact.PeriodEnd == currentEnd
        );
        _facts.RemoveAll(current.Contains);
        foreach (
            var (_, fact) in _facts.Where(f =>
                f.Fact.AccessionNumber == June2022 && f.Fact.PeriodEnd == comparativeEnd
            )
        )
            fact.FiscalYear = 2022;

        Shown(original: original).Should().NotContain(row => row.PeriodEnd == comparativeEnd);

        _facts.AddRange(current);
        Shown(original: original)
            .Should()
            .ContainSingle(row => row.PeriodEnd == currentEnd)
            .Which.Value.Should()
            .Be(156_184_000m);
    }

    [Fact]
    public void Fill_TheQuarterNeedsBothTheAmountAndAnExplicitQuarterLabel()
    {
        var comparativeEnd = new DateOnly(2021, 6, 30);
        var labelledOn = new DateOnly(2022, 8, 4);
        foreach (
            var (_, fact) in _facts.Where(f =>
                f.Fact.AccessionNumber == June2021 && f.Fact.PeriodEnd == comparativeEnd
            )
        )
            fact.FiscalPeriod = SecFiscalPeriod.FullYear;

        Shown(original: true, knownOn: labelledOn.AddDays(-1))
            .Should()
            .NotContain(row => row.PeriodEnd == comparativeEnd);

        var shown = Shown(original: true, knownOn: labelledOn)
            .Should()
            .ContainSingle(row => row.PeriodEnd == comparativeEnd)
            .Which;
        (shown.FiscalYear, shown.FiscalPeriod).Should().Be((2021, SecFiscalPeriod.Q2));
        shown.Value.Should().Be(149_890_000m);
        shown.FiledDate.Should().Be(labelledOn);
        shown.AccessionNumber.Should().Be(June2022);
    }

    [Fact]
    public void Fill_RecordedFilings_ShowEachQuarterFromAReportThatPrintsIt()
    {
        Described(Shown())
            .Should()
            .Equal(
                "2020 Q1 138423 2021-05-05",
                "2020 Q2 147300 2021-08-05",
                "2020 Q3 149248 2021-11-04",
                "2021 Q1 141933 2021-05-05",
                "2021 Q2 149890 2022-08-04",
                "2021 Q3 155480 2022-11-03",
                "2022 Q2 156184 2022-08-04",
                "2022 Q3 162028 2022-11-03"
            );
        // The report of March 2020 prints two provisions, so its quarter first counts a year later.
        Described(Shown(original: true))
            .Should()
            .Equal(
                "2020 Q1 138423 2021-05-05",
                "2020 Q2 147300 2021-08-05",
                "2020 Q3 149248 2021-11-04",
                "2021 Q1 141933 2021-05-05",
                "2021 Q2 149890 2021-08-05",
                "2021 Q3 155480 2021-11-04",
                "2022 Q2 156184 2022-08-04",
                "2022 Q3 162028 2022-11-03"
            );
        Shown()
            .Should()
            .OnlyContain(f =>
                BankStatedTotals.IsStated(f)
                && f.FinancialConceptId == BankTopLine.ConceptId
                && f.DocumentId == StatementOf(f.AccessionNumber).Filing.DocumentId
            );
    }

    [Theory]
    [InlineData("2020-12-31", null)]
    [InlineData("2021-05-04", null)]
    [InlineData("2021-05-05", "2021-05-05")]
    [InlineData("2022-12-31", "2021-05-05")]
    public void Fill_AsOfADay_NeverShowsAQuarterBeforeTheReportThatProvesIt(
        string day,
        string filed
    )
    {
        var quarter = Shown(knownOn: DateOnly.Parse(day))
            .SingleOrDefault(f => (f.FiscalYear, f.FiscalPeriod) == (2020, SecFiscalPeriod.Q1));

        (quarter?.FiledDate.ToString("yyyy-MM-dd")).Should().Be(filed);
    }

    [Fact]
    public void Fill_AForm_ShowsOnlyWhatThatFormStates()
    {
        Shown(form: DocumentType.TenQ).Should().HaveCount(8);
        Shown(form: DocumentType.TenK).Should().BeEmpty();
    }

    [Fact]
    public void Fill_AFinishedReading_FillsOnlyYearsWithoutAnotherMeasure()
    {
        var totals = BankStatedCandidates
            .Of([BankSumProof.Of(_facts)], _ => true)
            .Closing(_facts.Where(f => f.Tag == BankStatedTotals.TotalTag).Select(f => f.Fact))
            .Prove(_statements);
        FinancialFact Row(
            int year,
            SecFiscalPeriod period,
            string start,
            string end,
            Guid concept
        ) =>
            new()
            {
                EquityIssuerId = Issuer,
                FinancialConceptId = concept,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = DateOnly.Parse(start),
                PeriodEnd = DateOnly.Parse(end),
                FiscalYear = year,
                FiscalPeriod = period,
                Value = 1m,
            };
        List<FinancialFact> rows =
        [
            Row(2022, SecFiscalPeriod.FullYear, "2022-01-01", "2022-12-31", Guid.NewGuid()),
            Row(2021, SecFiscalPeriod.Q2, "2021-04-01", "2021-06-30", BankTopLine.ConceptId),
        ];

        var filled = totals.Fill(rows);

        filled.Take(2).Should().Equal(rows);
        Described(filled.Skip(2))
            .Should()
            .Equal(
                "2020 Q1 138423 2021-05-05",
                "2020 Q2 147300 2021-08-05",
                "2020 Q3 149248 2021-11-04",
                "2021 Q1 141933 2021-05-05",
                "2021 Q3 155480 2022-11-03"
            );
    }

    [Fact]
    public void Prove_AnAnnualReport_StatesItsYearsAndNoOtherFormDoes()
    {
        AddFiling(RecordedBankStatements.YearFacts);
        _statements.Add(Published(RecordedBankStatements.Year()));

        Described(Shown(form: DocumentType.TenK))
            .Should()
            .Equal("2021 FullYear 447303 2023-02-21", "2022 FullYear 456293 2023-02-21");

        foreach (var (_, fact) in _facts.Where(f => f.Fact.Form == DocumentType.TenK))
            fact.Form = DocumentType.TenQ;
        Replace(
            "0000000001-23-000001",
            own =>
                own with
                {
                    Form = DocumentType.TenQ,
                    Filing = own.Filing with { Form = DocumentType.TenQ },
                }
        );
        Shown().Should().NotContain(f => f.FiscalPeriod == SecFiscalPeriod.FullYear);
    }

    [Fact]
    public void Prove_AnyPrintedFigureOff_RefusesTheWholeStatement()
    {
        Quarter(2022, SecFiscalPeriod.Q3).Should().NotBeNull();
        foreach (var row in StatementOf(September2022).Payload.Rows.Where(row => !row.IsAbstract))
            for (var column = 0; column < row.Values.Count; column++)
            {
                var filed = row.Values[column];
                foreach (var other in new[] { filed + 1m, filed - 1m, null })
                {
                    row.Values[column] = other;
                    Quarter(2022, SecFiscalPeriod.Q3)
                        .Should()
                        .BeNull($"{row.Label} in column {column} reads {other}");
                }
                row.Values[column] = filed;
            }
        Quarter(2022, SecFiscalPeriod.Q3).Should().NotBeNull();
    }

    // The loan part alone (6.347 million) is tagged beside the provision the statement prints (6.087 million).
    [Fact]
    public void Prove_AnotherProvisionThanTheStatementPrints_Refuses()
    {
        var provision = Line(September2022, "ProvisionForLoanLeaseAndOtherLosses");
        provision.Concept = "ProvisionForLoanLossesExpensed";
        Quarter(2022, SecFiscalPeriod.Q3).Should().BeNull();
        provision.Values[0] = 6347m;
        Quarter(2022, SecFiscalPeriod.Q3).Should().BeNull();
    }

    [Fact]
    public void Prove_ANarrowerProvisionLabel_RefusesDespiteMatchingAmounts()
    {
        Line(June2022, "ProvisionForLoanLossesExpensed").Label = "Provision for loan losses only";

        Quarter(2022, SecFiscalPeriod.Q2).Should().BeNull();
    }

    [Fact]
    public void Prove_AnUnconsolidatedStatement_Refuses()
    {
        Replace(
            September2022,
            own => own with { Title = "UNCONSOLIDATED STATEMENTS OF OPERATIONS" }
        );

        Quarter(2022, SecFiscalPeriod.Q3).Should().BeNull();
    }

    public static IEnumerable<object[]> StatementChanges =>
        Changes.Keys.Select(key => new object[] { key });

    private static readonly Dictionary<string, Action<PublishedIncomeStatement>> Changes = new()
    {
        ["operating income under its own name"] = s => Total(s).Label = "Operating income",
        ["a part of the total"] = s => Total(s).Label = "Total non-interest income (selected fees)",
        ["no total"] = s => Total(s).IsTotal = false,
        ["another tag"] = s => Total(s).Concept = "OtherOperatingIncome",
        ["the company's own tag"] = s => Total(s).Taxonomy = "bank",
        ["a segment"] = s => Total(s).PresentationContext = "Segment",
        ["a segment's line above it"] = s => s.Payload.Rows[5].PresentationContext = "Segment",
        ["a second total of the name"] = s =>
            s.Payload.Rows.Add(
                new()
                {
                    Label = "Total noninterest income",
                    Taxonomy = "us-gaap",
                    Concept = "OtherIncome",
                    Values = [.. Total(s).Values],
                }
            ),
        ["a conflicting total with the words reversed"] = s =>
        {
            var total = Total(s);
            s.Payload.Rows.Insert(
                s.Payload.Rows.IndexOf(total) + 1,
                new()
                {
                    Label = "Non-interest income, total",
                    Taxonomy = "bank",
                    Concept = "OtherIncomeTotal",
                    IsTotal = true,
                    Values = [.. total.Values.Select(value => value + 1m)],
                }
            );
        },
        ["a line tagged noninterest income"] = s =>
            s.Payload.Rows.Add(
                new()
                {
                    Label = "Other",
                    Taxonomy = "us-gaap",
                    Concept = "NoninterestIncome",
                    Values = [.. Total(s).Values],
                }
            ),
        ["a revenue total of its own"] = s =>
            s.Payload.Rows.Add(
                new()
                {
                    Label = "Total revenue",
                    Taxonomy = "bank",
                    Concept = "TotalRevenue",
                    IsTotal = true,
                    Values = [.. Total(s).Values],
                }
            ),
        ["no heading"] = s => s.Payload.Rows[3].Label = "Operating income:",
        ["another heading inside"] = s =>
            s.Payload.Rows.Insert(8, new() { Label = "Other gains:", IsAbstract = true }),
        ["a component beside the subtotal that holds it"] = s => s.Payload.Rows[4].Depth = 0,
        ["a subtotal marked as a line"] = s => s.Payload.Rows[8].IsTotal = false,
        ["the total above its components"] = s =>
        {
            var total = Total(s);
            s.Payload.Rows.Remove(total);
            s.Payload.Rows.Insert(4, total);
        },
        ["no currency"] = s => s.Payload.Columns[0].Currency = null,
        ["another currency"] = s => s.Payload.Columns[1].Currency = "CAD",
        ["another scale"] = s => s.Payload.Columns[0].Scale = 1,
        ["a column twice"] = s => s.Payload.Columns[1] = s.Payload.Columns[0],
        ["a date in place of a period"] = s => s.Payload.Columns[0].IsInstant = true,
        ["an unread length"] = s => s.Payload.Columns[0].Duration = "13 Weeks Ended",
        ["another day"] = s => s.Payload.Columns[0].PeriodEnd = new DateOnly(2022, 9, 24),
    };

    private static ReportedStatementRow Total(PublishedIncomeStatement statement) =>
        statement.Payload.Rows.Single(row => row.Label == "Total non-interest income");

    [Theory]
    [MemberData(nameof(StatementChanges))]
    public void Prove_AStatementThatPrintsSomethingElse_Refuses(string change)
    {
        Changes[change](StatementOf(September2022));

        Quarter(2022, SecFiscalPeriod.Q3).Should().BeNull();
    }

    [Fact]
    public void Prove_AStatementOfAnotherFiling_Refuses()
    {
        var own = StatementOf(September2022);
        foreach (
            var other in new[]
            {
                own with
                {
                    Title = "STATEMENTS OF OPERATIONS",
                },
                own with
                {
                    Currency = "CAD",
                },
                own with
                {
                    Scale = 1,
                },
                own with
                {
                    Payload = null,
                },
                own with
                {
                    FiledDate = own.FiledDate.AddDays(1),
                },
                own with
                {
                    Form = DocumentType.TenQa,
                },
                own with
                {
                    PrimaryPeriodEnd = own.PrimaryPeriodEnd.AddDays(1),
                },
                own with
                {
                    EquityIssuerId = Guid.NewGuid(),
                },
                own with
                {
                    Filing = own.Filing with { EquityIssuerId = Guid.NewGuid() },
                },
                own with
                {
                    Filing = own.Filing with { AccessionNumber = June2022 },
                },
                own with
                {
                    Filing = own.Filing with { Form = DocumentType.TenK },
                },
                own with
                {
                    Filing = own.Filing with { FiledDate = own.FiledDate.AddDays(1) },
                },
            }
        )
        {
            Replace(September2022, _ => other);
            Quarter(2022, SecFiscalPeriod.Q3).Should().BeNull();
        }
        Replace(September2022, _ => own);
        Quarter(2022, SecFiscalPeriod.Q3).Should().NotBeNull();

        _statements.Add(own);
        Quarter(2022, SecFiscalPeriod.Q3).Should().BeNull("two statements leave the filing's open");
    }

    [Fact]
    public void Prove_AnyFactOfTheColumnOffOrAbsent_Refuses()
    {
        foreach (var line in new[] { "NII", "OPINC", "AFTER", "COST", "PROV2", "DOMESTIC" })
        {
            var fact = Fact(September2022, line, "2022-07-01", "2022-09-30");
            fact.Value += 1000m;
            Quarter(2022, SecFiscalPeriod.Q3).Should().BeNull($"{line} differs");
            fact.Value -= 1000m;
            fact.DimensionsKey = "segment";
            Quarter(2022, SecFiscalPeriod.Q3).Should().BeNull($"{line} is a segment's");
            fact.DimensionsKey = "";
        }
        Quarter(2022, SecFiscalPeriod.Q3).Should().NotBeNull();
    }

    [Fact]
    public void Prove_AFactOfAnotherPeriodDocumentOrLabel_Refuses()
    {
        var total = Fact(September2022, "OPINC", "2022-07-01", "2022-09-30");
        void Refused(Action change, Action back)
        {
            change();
            Quarter(2022, SecFiscalPeriod.Q3).Should().BeNull();
            back();
            Quarter(2022, SecFiscalPeriod.Q3).Should().NotBeNull();
        }

        Refused(
            () => total.PeriodStart = new(2022, 6, 30),
            () => total.PeriodStart = new(2022, 7, 1)
        );
        Refused(() => total.Unit = "CAD", () => total.Unit = "USD");
        Refused(() => total.DocumentId = Guid.NewGuid(), () => total.DocumentId = null);
        Refused(
            () => total.FiscalPeriod = SecFiscalPeriod.Q2,
            () => total.FiscalPeriod = SecFiscalPeriod.Q3
        );
    }

    [Theory]
    [InlineData("NONII=15585")]
    [InlineData("NII=146443 NONII=15585")]
    public void Prove_AFilingTagsNoninterestIncome_LeavesThePeriodToIt(string lines)
    {
        AddFiling($"0000000001-23-000001 10-K 2023-02-21 2022-07-01 2022-09-30 2022 Q3 {lines}");

        Quarter(2022, SecFiscalPeriod.Q3).Should().BeNull();
        Quarter(2022, SecFiscalPeriod.Q2).Should().NotBeNull();
        Shown(original: true)
            .Should()
            .ContainSingle(f => f.FiscalYear == 2022 && f.FiscalPeriod == SecFiscalPeriod.Q3)
            .Which.FiledDate.Should()
            .Be(new DateOnly(2022, 11, 3));
    }

    [Theory]
    // An amount moved between the two lines keeps the total.
    [InlineData("2022-07-01", "2022-09-30", "NII=146543 OPINC=15485", true)]
    [InlineData("2022-07-01", "2022-09-30", "NII=146443", true)]
    [InlineData("2022-07-01", "2022-09-30", "OPINC=15585", true)]
    [InlineData("2022-07-01", "2022-09-30", "NII=146443 OPINC=15586", false)]
    [InlineData("2022-07-01", "2022-09-30", "NII=146444", false)]
    [InlineData("2022-07-01", "2022-09-30", "OPINC=15586", false)]
    [InlineData("2022-06-30", "2022-09-30", "NII=146443 OPINC=15585", false)]
    public void Fill_ALaterFilingOfThePeriod_AgreesOrEmptiesOnlyTheCurrentReading(
        string start,
        string end,
        string lines,
        bool agrees
    )
    {
        AddFiling($"0000000001-23-000001 10-K 2023-02-21 {start} {end} 2022 Q3 {lines}");

        (Quarter(2022, SecFiscalPeriod.Q3) != null).Should().Be(agrees);
        Shown(original: true).Should().HaveCount(8);
        Shown(knownOn: new(2023, 2, 20)).Should().HaveCount(8);
    }

    [Fact]
    public void Fill_AnEarlierFilingOfAnotherTotal_EmptiesTheOriginalReadingToo()
    {
        AddFiling(
            "0000000001-22-000001 8-K 2022-10-20 2022-07-01 2022-09-30 2022 Q3 NII=146443 OPINC=15600"
        );

        Shown(original: true).Should().HaveCount(7);
        Quarter(2022, SecFiscalPeriod.Q3).Should().BeNull();
    }

    [Theory]
    [InlineData("2022-11-03")]
    [InlineData("2023-02-21")]
    public void Fill_ALowerPriorityReleaseCannotReplaceThePeriodicComponents(string filed)
    {
        AddFiling(
            $"0000000001-23-000001 8-K {filed} 2022-07-01 2022-09-30 2022 Q3 NII=146400 NONII=15628"
        );

        var release = BankTopLine.PickForPeriod(null, _facts[^2].Fact, _facts[^1].Fact);
        var q = Shown(selected: [release])
            .Should()
            .ContainSingle(f => f.FiscalYear == 2022 && f.FiscalPeriod == SecFiscalPeriod.Q3)
            .Which;
        q.Value.Should().Be(162_028_000m);
        q.FiledDate.Should().Be(new DateOnly(2022, 11, 3));
        q.AccessionNumber.Should().Be(September2022);
    }
}
