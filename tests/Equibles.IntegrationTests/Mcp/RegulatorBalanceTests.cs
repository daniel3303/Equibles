using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class RegulatorBalanceTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Japan = "edinet:SingleClassOrdinarySharesIssued";
    private const string Korea = "dart:SingleClassOrdinarySharesIssued";
    private const string Filing = "EDINET-S100YEPB";
    private static readonly DateOnly End = new(2026, 3, 31);
    private readonly EquityIssuer _issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
        Id: Guid.NewGuid(),
        Ticker: "FIRST",
        Name: "First",
        Cik: "0000000001"
    );
    private readonly EquityIssuer _other = Equibles.TestSupport.EquityIssuerSeed.Create(
        Id: Guid.NewGuid(),
        Ticker: "SECOND",
        Name: "Second",
        Cik: "0000000002"
    );
    private readonly Dictionary<string, FinancialConcept> _concepts = [];

    private FinancialFactsTools Tools() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>()
        );

    private FinancialFact Add(
        string tag,
        decimal value,
        string unit = "shares",
        string accession = Filing,
        EquityIssuer issuer = null,
        DateOnly? date = null,
        FinancialFactSource source = FinancialFactSource.ExchangeDisclosure
    )
    {
        if (!_concepts.TryGetValue(tag, out var concept))
        {
            concept = new FinancialConcept
            {
                Taxonomy = tag.Contains(':') ? FactTaxonomy.Custom : FactTaxonomy.IfrsFull,
                Tag = tag,
            };
            _concepts.Add(tag, concept);
            DbContext.Add(concept);
        }
        var fact = new FinancialFact
        {
            EquityIssuerId = (issuer ?? _issuer).Id,
            FinancialConceptId = concept.Id,
            Unit = unit,
            Value = value,
            PeriodType = FactPeriodType.Instant,
            PeriodStart = date ?? End,
            PeriodEnd = date ?? End,
            FiscalYear = (date ?? End).Year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TwentyF,
            FiledDate = End.AddDays(90),
            AccessionNumber = accession,
            Source = source,
        };
        DbContext.Add(fact);
        return fact;
    }

    [Fact]
    public async Task Issued_OnlyThePeriodEndLegalCountSurvivesHistoryComparisonAndBulkSelection()
    {
        DbContext.AddRange(_issuer, _other);
        Add("Assets", 100, "JPY");
        var issued = Add(Japan, 12_810_089);
        var amount = Add(Japan, 99_000_001, "JPY");
        var duration = Add(Japan, 99_000_002);
        duration.PeriodType = FactPeriodType.Duration;
        duration.PeriodStart = End.AddYears(-1).AddDays(1);
        Add(Japan, 99_000_003, date: End.AddDays(1));
        Add(Japan, 99_000_004).DimensionsKey = "member";
        Add(Korea, 99_000_005);
        Add(
            Japan,
            99_000_006,
            source: FinancialFactSource.FilingXbrl,
            accession: "EDINET-extension"
        );
        Add("Assets", 200, "JPY", "EDINET-extension");
        Add(
            "NumberOfSharesIssued",
            99_000_007,
            "USD",
            "sec-note",
            source: FinancialFactSource.CompanyFacts
        );
        Add(
            "NumberOfSharesIssued",
            99_000_008,
            accession: "sec",
            issuer: _other,
            source: FinancialFactSource.FilingXbrl
        );
        Add(Japan, 99_000_009, issuer: _other);
        Add("Assets", 100, "JPY", issuer: _other, date: End.AddDays(1));
        foreach (var value in new[] { -1m, 0m, 1.5m })
        {
            var accession = "DART-invalid" + value;
            Add("Assets", 100, "KRW", accession);
            Add(Korea, value, accession: accession);
        }
        Add("Assets", 100, "KRW", "DART-valid", _other);
        Add(Korea, 99_000_010, accession: "DART-valid", issuer: _other, date: End.AddDays(5));
        Add(Korea, 99_000_011, accession: "DART-another", issuer: _other);
        Add("Assets", 100, "KRW", "DART-another", _other, End.AddDays(-1));
        Add(Japan, 99_000_012, accession: "EDINET-other");
        Add("Assets", 100, "JPY", "EDINET-other", _other);
        Add(Japan, 99_000_013, accession: "EDINET-duration").PeriodType = FactPeriodType.Duration;
        Add("Assets", 100, "JPY", "EDINET-duration");
        Add(Japan, 99_000_014, accession: "EDINET-span").PeriodStart = End.AddDays(-1);
        Add("Assets", 100, "JPY", "EDINET-span");
        Add(Japan, 99_000_015, accession: "EDINET-note");
        Add("NumberOfSharesIssued", 100, "JPY", "EDINET-note");
        Add(Korea, 21_555_000, accession: "DART-valid", issuer: _other);
        await DbContext.SaveChangesAsync();

        var history = await Tools().GetFinancialFact("FIRST", "shares-issued");
        history
            .Should()
            .Contain("12,810,089")
            .And.NotContain("99,000")
            .And.Contain("treasury")
            .And.Contain("as filed");
        var comparison = await Tools()
            .CompareFinancialFact(["FIRST", "SECOND"], "shares-issued", 2026, "FY");
        comparison
            .Should()
            .Contain("12,810,089")
            .And.Contain("21,555,000")
            .And.NotContain("99,000")
            .And.Contain("treasury");
        (await Tools().GetFinancialFact("FIRST", "shares-outstanding"))
            .Should()
            .Contain("No 'shares-outstanding'");
        var lines = await new FinancialConceptRepository(DbContext).Resolve(
            [FactTaxonomy.Custom],
            [Japan, Korea]
        );
        var repo = new FinancialFactRepository(DbContext);
        (
            await repo.GetConsolidatedByIssuerIds([_issuer.Id, _other.Id], lines)
                .Select(f => f.Value)
                .ToListAsync()
        )
            .Should()
            .BeEquivalentTo([12_810_089m, 21_555_000m]);
        var withheld = await repo.GetWithheldConsolidatedIds(_issuer.Id).ToListAsync();
        withheld.Should().Contain(amount.Id).And.NotContain(issued.Id);
        var ids = lines.Select(line => line.Id).ToArray();
        (
            await repo.GetConsolidatedByIssuerIds([_issuer.Id, _other.Id])
                .Where(f => ids.Contains(f.FinancialConceptId))
                .Select(f => f.Value)
                .ToListAsync()
        )
            .Should()
            .BeEquivalentTo([12_810_089m, 21_555_000m]);
        (await repo.GetConsolidatedByIssuerId(_issuer.Id, lines).Select(f => f.Value).ToListAsync())
            .Should()
            .Equal(12_810_089m);
    }

    [Fact]
    public async Task Issued_AnIfrsNoteAloneCannotSupplyHistoryOrComparison()
    {
        DbContext.Add(_issuer);
        Add(
            "NumberOfSharesIssued",
            93_540_000,
            accession: "sec",
            source: FinancialFactSource.FilingXbrl
        );
        await DbContext.SaveChangesAsync();
        (await Tools().GetFinancialFact("FIRST", "shares-issued"))
            .Should()
            .Contain("No 'shares-issued'");
        (await Tools().CompareFinancialFact(["FIRST"], "shares-issued", 2026, "FY"))
            .Should()
            .NotContain("93,540,000");
    }

    [Fact]
    public async Task Issued_TwoForOneSplit_ReportsBothLegalCountsAndRefusesChangesAcrossTheSplit()
    {
        DbContext.Add(_issuer);
        foreach (var yearsBack in new[] { 0, 1, 5 })
        {
            var end = End.AddYears(-yearsBack);
            var accession = "EDINET-" + end.Year;
            Add("Assets", 100, "JPY", accession, date: end).FiledDate = end.AddDays(90);
            Add(Japan, yearsBack == 0 ? 200 : 100, accession: accession, date: end).FiledDate =
                end.AddDays(90);
        }
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = _issuer.Id,
                EquityListingId = _issuer.Presentation.EquityListingId,
                PriceSeriesTicker = "FIRST",
                EffectiveDate = End.AddYears(-1).AddDays(1),
                Numerator = 2,
                Denominator = 1,
            }
        );
        await DbContext.SaveChangesAsync();

        using var scope = McpResultCapture.Begin();
        var result = await Tools().GetFinancialFact("FIRST", "shares-issued");
        var history = scope.Get<FinancialFactHistoryCapture>();
        result
            .Should()
            .Contain("100 (as filed)")
            .And.Contain("200 (as filed)")
            .And.Contain("without split adjustment");
        history
            .Rows.Select(r => (r.PeriodEnd, r.Value, r.AsFiled))
            .Should()
            .Equal(
                (End, 200m, true),
                (End.AddYears(-1), 100m, true),
                (End.AddYears(-5), 100m, true)
            );
        history.Rows[0].YearChangeRefusal.Should().Be(ChangeRefusal.ShareBasisChanged);
        history.Rows[0].FiveYearChangeRefusal.Should().Be(ChangeRefusal.ShareBasisChanged);
        history.Notes.Should().Contain(RegulatorBalances.IssuedBasisNote);

        var comparison = await Tools().CompareFinancialFact(["FIRST"], "shares-issued", 2025, "FY");
        comparison.Should().Contain("100 (as filed)").And.Contain("2025-03-31");
        var row = scope.Get<FinancialFactComparisonCapture>().Rows.Single().Fact;
        (row.AsFiled, row.PeriodEnd, row.Value).Should().Be((true, End.AddYears(-1), 100m));
    }

    private static readonly (string Alias, string Tag, long Value, string Unit)[] DartComponents =
    [
        (
            "current-loans-received-and-current-portion-of-noncurrent-loans-received",
            "ifrs-full:CurrentLoansReceivedAndCurrentPortionOfNoncurrentLoansReceived",
            31_000_000,
            "KRW"
        ),
        (
            "noncurrent-portion-of-noncurrent-loans-received",
            "ifrs-full:NoncurrentPortionOfNoncurrentLoansReceived",
            54_000_000,
            "KRW"
        ),
        (
            "current-portion-of-bond-with-warrant",
            "dart:CurrentPortionOfBondWithWarrant",
            7_000_000,
            "KRW"
        ),
    ];

    [Fact]
    public async Task Debt_DartComponentsRequireTheirExactAccountAndReport()
    {
        DbContext.Add(_issuer);
        Add("Assets", 100, "KRW", "DART-report");
        Add("Assets", 100, "KRW", "EDINET-report");
        foreach (var line in DartComponents)
        {
            var localName = line.Tag.Split(':')[1];
            Add("issuer:" + localName, 11, "KRW", "DART-report");
            Add(localName, 12, "KRW", "DART-report");
            Add(line.Tag, 13, "KRW", "EDINET-report");
            Add(line.Tag, 14, "KRW", "DART-report", source: FinancialFactSource.FilingXbrl);
            Add(line.Tag, 15, "USD", "DART-report");
            Add(line.Tag, 16, "KRW", "DART-report").DimensionsKey = "member";
            Add(line.Tag, 17, "KRW", "DART-report").PeriodStart = End.AddDays(-1);
        }
        await DbContext.SaveChangesAsync();

        var tools = Tools();
        foreach (var line in DartComponents)
            (await tools.GetFinancialFact("FIRST", line.Alias))
                .Should()
                .Contain($"No '{line.Alias}' data");

        var retained = await new FinancialFactRepository(DbContext)
            .GetConsolidatedByIssuerId(_issuer.Id)
            .Select(f => f.Value)
            .ToListAsync();
        retained.Should().BeEquivalentTo([100m, 100m, 11m, 11m, 11m, 12m, 12m, 12m]);
    }

    [Fact]
    public async Task Debt_SeparateLinesReadOnlyTheirOwnAmountAndCurrencyInHistoryAndComparison()
    {
        // Amounts from EDINET S100YBTV, S100YFP2 and S100WHTQ, and DART's loan and bond disclosures.
        // Put the lines side by side to expose any accidental fallback or summation.
        (string Alias, string Tag, long Value, string Unit)[] lines =
        [
            ("short-term-loans-payable", "jppfs_cor:ShortTermLoansPayable", 20_175_000_000, "JPY"),
            (
                "current-portion-of-long-term-loans-payable",
                "jppfs_cor:CurrentPortionOfLongTermLoansPayable",
                15_000_000_000,
                "JPY"
            ),
            ("current-portion-of-bonds", "jppfs_cor:CurrentPortionOfBonds", 40_000_000, "JPY"),
            ("commercial-paper", "jppfs_cor:CommercialPapersLiabilities", 47_000_000_000, "JPY"),
            ("long-term-loans-payable", "jppfs_cor:LongTermLoansPayable", 50_000_000_000, "JPY"),
            ("bonds-payable", "jppfs_cor:BondsPayable", 40_000_000_000, "JPY"),
            (
                "current-borrowings-excluding-bonds",
                "jpigp_cor:BorrowingsCLIFRS",
                34_070_000_000,
                "JPY"
            ),
            (
                "noncurrent-borrowings-excluding-bonds",
                "jpigp_cor:BorrowingsNCLIFRS",
                10_052_000_000,
                "JPY"
            ),
            ("dart-short-term-borrowings", "dart:ShortTermBorrowings", 790_688_000_000, "KRW"),
            .. DartComponents,
            ("short-term-borrowings", "ifrs-full:ShorttermBorrowings", 19_507_863_856, "KRW"),
            (
                "current-portion-of-long-term-borrowings",
                "ifrs-full:CurrentPortionOfLongtermBorrowings",
                0,
                "USD"
            ),
            (
                "other-current-borrowings-and-current-portion-of-other-noncurrent-borrowings",
                "ifrs-full:OtherCurrentBorrowingsAndCurrentPortionOfOtherNoncurrentBorrowings",
                2_232_500_000,
                "KRW"
            ),
            ("current-bonds-issued", "dart:CurrentBondsIssued", 600_000_000, "KRW"),
            (
                "current-portion-of-convertible-bonds",
                "dart:CurrentPortionOfConvertibleBonds",
                17_304_697,
                "USD"
            ),
            ("long-term-borrowings-gross", "dart:LongTermBorrowingsGross", 45_857_500_000, "KRW"),
            (
                "noncurrent-portion-of-noncurrent-bonds-issued",
                "ifrs-full:NoncurrentPortionOfNoncurrentBondsIssued",
                1_800_000_000,
                "KRW"
            ),
        ];
        DbContext.Add(_issuer);
        foreach (var group in lines.GroupBy(line => line.Unit))
        {
            var accession = group.Key == "JPY" ? "EDINET-S100YBTV" : "DART-" + group.Key;
            Add("Assets", 100, group.Key, accession);
            foreach (var line in group)
                Add(line.Tag, line.Value, line.Unit, accession);
        }
        Add("dart:CurrentBondsIssued", 99_000_001, "JPY", "EDINET-S100YBTV");
        Add("jppfs_cor:BondsPayable", 99_000_002, "USD", "EDINET-S100YBTV");
        Add(
            "jppfs_cor:CommercialPapersLiabilities",
            99_000_003,
            "JPY",
            "sec-note",
            source: FinancialFactSource.FilingXbrl
        );
        await DbContext.SaveChangesAsync();

        var tools = Tools();
        foreach (var line in lines)
        {
            using var scope = McpResultCapture.Begin();
            var history = await tools.GetFinancialFact("FIRST", line.Alias);
            history.Should().Contain(line.Unit);
            var value = scope.Get<FinancialFactHistoryCapture>().Rows.Single();
            (value.PeriodEnd, value.Value, value.Unit)
                .Should()
                .Be((End, (decimal)line.Value, line.Unit));
            var comparison = await tools.CompareFinancialFact(["FIRST"], line.Alias, 2026, "FY");
            comparison.Should().Contain(line.Unit);
            var compared = scope.Get<FinancialFactComparisonCapture>().Rows.Single().Fact;
            (compared.Value, compared.Unit).Should().Be((value.Value, value.Unit));
        }
        foreach (var alias in new[] { "short-term-debt", "long-term-debt" })
        {
            FinancialConceptAliases.TryResolve(alias, out var valuationInputs).Should().BeTrue();
            valuationInputs.Should().NotContain(c => c.Taxonomy == FactTaxonomy.Custom);
            (await tools.GetFinancialFact("FIRST", alias)).Should().Contain($"No '{alias}' data");
            (await tools.CompareFinancialFact(["FIRST"], alias, 2026, "FY"))
                .Should()
                .Contain($"No '{alias}' data");
        }
    }
}
