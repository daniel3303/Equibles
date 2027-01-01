using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The ledger of share count scales over stored facts, from the recorded filings of Acadia (a six-month count tagged in
/// thousands) and Green Brick (a quarter's repurchases tagged a thousand times too large): what is stored, what the
/// ledger keeps, and that an undo gives every row back.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ShareCountScaleGateTests : ParadeDbMcpTestBase
{
    private const string Basic = "WeightedAverageNumberOfSharesOutstandingBasic";
    private const string Repurchased = "StockRepurchasedDuringPeriodShares";

    private static readonly ShareCountFamily[] Both = Enum.GetValues<ShareCountFamily>();
    private static readonly DateOnly YearStart = new(2025, 1, 1);
    private static readonly DateOnly HalfEnd = new(2025, 6, 30);

    private sealed record Filing(string Accession, DateOnly Filed);

    private static readonly Filing Then = new("0000950170-25-104295", new(2025, 8, 7));
    private static readonly Filing Later = new("0001193125-26-333243", new(2026, 8, 5));

    private EquityIssuer _issuer;

    public ShareCountScaleGateTests(ParadeDbFixture fixture)
        : base(fixture) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ACAD",
            Name: "Acadia",
            Cik: "0001070494",
            TradingCurrency: "USD"
        );
        _issuer.Presentation.Listing.TradingCurrency = "USD";
        DbContext.Add(_issuer);
        await DbContext.SaveChangesAsync();
    }

    // The 10-Q that tags the count in thousands, and the one a year later that tags it in full.
    private async Task FileThen()
    {
        await File(
            Then,
            (Basic, "shares", 167_321m, 0),
            ("EarningsPerShareBasic", "USD/shares", 0.27m, 2),
            ("NetIncomeLoss", "USD", 45_653_000m, -3)
        );
        var day = new DateOnly(2025, 7, 30);
        await Add(Then, ShareCountScale.CoverCount, "shares", day, day, 168_712_220m, 0);
    }

    private Task FileLater() => File(Later, (Basic, "shares", 167_321_000m, -3));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Settle_EitherFilingFirst_StoresTheProvenCountAndKeepsTheFiledOne(
        bool wrongFirst
    )
    {
        foreach (var file in wrongFirst ? [FileThen, FileLater] : new[] { FileLater, FileThen })
        {
            await file();
            await Settle(Both);
        }

        (await Count(Then)).Should().Be(167_321_000m);
        (await Count(Later)).Should().Be(167_321_000m);
        var all = (await Ledger()).Where(row => row.EndedAt == null).ToList();
        all.Select(row => (row.Outcome, row.KnownFrom, row.KnownUntil))
            .Should()
            .BeEquivalentTo([
                (ShareCountScaleOutcome.Refused, Then.Filed, (DateOnly?)Later.Filed),
                (ShareCountScaleOutcome.ReadAtProvenScale, Later.Filed, null),
            ]);
        var standing = all.Single(row => row.KnownUntil == null);
        standing.FiledValue.Should().Be(167_321m);
        standing.FiledDecimals.Should().Be(0);
        standing.Factor.Should().Be(1_000m);
        standing.RuleVersion.Should().Be(ShareCountScale.Version);
        standing.Evidence.Should().Contain(Later.Accession).And.Contain("EarningsPerShare");
        // A view of the year before the second filing finds the count refused, as the filing itself showed.
        ShareCountScaleDecision.ValueOn(all, 167_321m, Later.Filed.AddDays(-1)).Should().BeNull();
        ShareCountScaleDecision.ValueOn(all, 167_321m, Later.Filed).Should().Be(167_321_000m);
        ShareCountScaleDecision
            .ValueOn(all, 167_321m, Then.Filed.AddDays(-1))
            .Should()
            .Be(167_321m);
    }

    [Fact]
    public async Task Settle_OneProofThenASecond_RefusesThenCorrectsAndKeepsBothDecisions()
    {
        await FileThen();
        await Settle(Both);
        (await Count(Then)).Should().BeNull();

        await FileLater();
        await Settle(Both);

        (await Count(Then)).Should().Be(167_321_000m);
        (await Ledger())
            .Select(row => (row.Outcome, row.KnownUntil, Ended: row.EndedAt != null))
            .Should()
            .BeEquivalentTo([
                (ShareCountScaleOutcome.Refused, null, true),
                (ShareCountScaleOutcome.Refused, (DateOnly?)Later.Filed, false),
                (ShareCountScaleOutcome.ReadAtProvenScale, null, false),
            ]);
    }

    // A third filing that gives a different scale leaves nothing proven.
    [Fact]
    public async Task Settle_LaterFilingOverturnsTheProof_StoresTheFiledCountAgain()
    {
        await FileThen();
        await FileLater();
        await Settle(Both);

        var third = new Filing("0001193125-26-400000", new(2026, 9, 1));
        await File(third, (Basic, "shares", 167_321_000_000m, -3));
        await Settle(Both);

        (await Count(Then)).Should().Be(167_321m);
        (await Fact(Then)).Decimals.Should().Be(0);
        // The correction stays for the days it was supported.
        var all = (await Ledger()).Where(row => row.AccessionNumber == Then.Accession).ToList();
        ShareCountScaleDecision
            .ValueOn(all, 167_321m, third.Filed.AddDays(-1))
            .Should()
            .Be(167_321_000m);
        ShareCountScaleDecision.ValueOn(all, 167_321m, third.Filed).Should().Be(167_321m);
    }

    [Fact]
    public async Task Settle_RecordedSplitExplainsTheGap_StoresTheFiledCountAgain()
    {
        await FileThen();
        await FileLater();
        await Settle(Both);

        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = _issuer.Id,
                EffectiveDate = new DateOnly(2026, 3, 2),
                Numerator = 1_000m,
                Denominator = 1m,
            }
        );
        await DbContext.SaveChangesAsync();
        await Settle(Both);

        (await Count(Then)).Should().Be(167_321m);
    }

    // An import stores the count as filed again: the standing decision is applied, not taken a second time.
    [Fact]
    public async Task Settle_ImportStoredTheFiledCountAgain_AppliesTheStandingDecision()
    {
        await FileThen();
        await FileLater();
        await Settle(Both);
        await DbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.AccessionNumber == Then.Accession && fact.FinancialConcept.Tag == Basic
            )
            .ExecuteUpdateAsync(setters => setters.SetProperty(fact => fact.Value, 167_321m));

        (await Settle(Both)).Should().Be(0);

        // The import states no precision, and the ledger still has it.

        (await Count(Then))
            .Should()
            .Be(167_321_000m);
        (await Ledger()).Should().HaveCount(2).And.OnlyContain(row => row.EndedAt == null);
    }

    // The filing now states what the gate had proven. Its precision, or the import's word, says the value is its own: nothing
    // contradicts it, and an undo must not put the old mistake back.
    [Theory]
    [InlineData(-3, false)]
    [InlineData(null, true)]
    public async Task Undo_AfterAnImportThatStatesTheProvenValue_KeepsIt(
        int? decimals,
        bool toldByTheImport
    )
    {
        await FileThen();
        await FileLater();
        await Settle(Both);
        await DbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.AccessionNumber == Then.Accession && fact.FinancialConcept.Tag == Basic
            )
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(fact => fact.Value, 167_321_000m)
                    .SetProperty(fact => fact.Decimals, decimals)
            );
        FinancialFact[] imported = toldByTheImport ? [await Fact(Then)] : [];

        if (toldByTheImport)
        {
            await Settle(Both, imported);
            (await Ledger())
                .Where(row => row.AccessionNumber == Then.Accession)
                .Should()
                .OnlyContain(row => row.EndedAt != null);
        }
        await Undo(Both);

        (await Count(Then)).Should().Be(167_321_000m);
        (await Fact(Then)).Decimals.Should().Be(decimals);
    }

    // The refused fact's filing text was deleted before a later filing corrected it.
    [Fact]
    public async Task Settle_RefusalCorrectedAfterItsDocumentIsGone_StoresTheCountWithoutTheLink()
    {
        var document = new Document
        {
            EquityIssuerId = _issuer.Id,
            Content = new Equibles.Media.Data.Models.File(),
            DocumentType = DocumentType.TenQ,
            ReportingDate = Then.Filed,
            ReportingForDate = HalfEnd,
            AccessionNumber = Then.Accession,
        };
        DbContext.Add(document);
        await FileThen();
        await DbContext
            .Set<FinancialFact>()
            .Where(fact => fact.AccessionNumber == Then.Accession)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(fact => fact.DocumentId, document.Id)
            );
        await Settle(Both);
        (await Count(Then)).Should().BeNull();
        await DbContext
            .Set<FinancialFact>()
            .Where(fact => fact.DocumentId == document.Id)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(fact => fact.DocumentId, (Guid?)null)
            );
        await DbContext.Set<Document>().Where(row => row.Id == document.Id).ExecuteDeleteAsync();

        await FileLater();
        await Settle(Both);

        var fact = await Fact(Then);
        fact.Value.Should().Be(167_321_000m);
        fact.DocumentId.Should().BeNull();
    }

    // The refusal of October 2026 rests on a close of 68 dollars, and no consolidation that the stored closes do not carry
    // may touch it. One they carry comes out again, and is the same evidence.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Settle_ConsolidationAfterTheFiling_LeavesThePastDecisionAlone(
        bool effective,
        bool inPrices
    )
    {
        await FileRepurchases();
        await Settle(Both);
        var before = (await Ledger()).Select(Row).ToList();
        (await Ledger())
            .Should()
            .ContainSingle()
            .Which.Outcome.Should()
            .Be(ShareCountScaleOutcome.Refused);

        var day = effective ? new DateOnly(2026, 11, 16) : new DateOnly(2030, 1, 2);
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = _issuer.Id,
                EquityListingId = _issuer.Presentation.EquityListingId,
                PriceSeriesTicker = "ACAD",
                EffectiveDate = day,
                Numerator = 1m,
                Denominator = 1_000m,
                PriceAdjustmentAppliedTime = inPrices
                    ? day.AddDays(2).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)
                    : null,
            }
        );
        await DbContext.SaveChangesAsync();
        if (inPrices)
            await DbContext
                .Set<EquityDailyStockPrice>()
                .ExecuteUpdateAsync(setters => setters.SetProperty(bar => bar.Close, 68_000m));

        (await Settle(Both)).Should().Be(0);
        (await Ledger()).Select(Row).Should().BeEquivalentTo(before);
    }

    // A price that was wrong and is stored anew is other evidence, though it says the same.
    [Fact]
    public async Task Settle_TheCloseItselfChanges_DecidesAgain()
    {
        await FileRepurchases();
        await Settle(Both);
        await DbContext
            .Set<EquityDailyStockPrice>()
            .ExecuteUpdateAsync(setters => setters.SetProperty(bar => bar.Close, 71m));

        (await Settle(Both)).Should().Be(2);

        (await Ledger())
            .Select(row => (row.Outcome, Ended: row.EndedAt != null))
            .Should()
            .BeEquivalentTo([
                (ShareCountScaleOutcome.Refused, true),
                (ShareCountScaleOutcome.Refused, false),
            ]);
    }

    private static object Row(ShareCountScaleDecision row) =>
        new
        {
            row.Id,
            row.Outcome,
            row.Evidence,
            row.KnownFrom,
            row.KnownUntil,
            row.DecidedAt,
            row.EndedAt,
        };

    // From the row alone: what each figure was stated to, what the guard chose from and the splits that were looked at.
    [Fact]
    public async Task Settle_Decision_KeepsEveryDatedInput()
    {
        await FileThen();
        await FileLater();
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = _issuer.Id,
                EffectiveDate = new DateOnly(2019, 3, 4),
                Numerator = 2m,
                Denominator = 1m,
            }
        );
        await DbContext.SaveChangesAsync();

        await Settle(Both);

        var row = (await Ledger()).Single(row => row.KnownUntil == null);
        using var evidence = System.Text.Json.JsonDocument.Parse(row.Evidence);
        var root = evidence.RootElement;
        root.GetProperty("splits")[0]
            .GetProperty("effective")
            .GetString()
            .Should()
            .Be("2019-03-04");
        var guard = root.GetProperty("guard");
        guard.GetProperty("figures")[0].GetProperty("filed").GetString().Should().Be("2025-08-07");
        guard
            .GetProperty("chosenFrom")[0]
            .GetString()
            .Should()
            .Contain(Then.Accession)
            .And.Contain("168712220");
        root.GetProperty("proofs")
            .EnumerateArray()
            .SelectMany(proof => proof.GetProperty("figures").EnumerateArray())
            .Select(figure =>
                (
                    figure.GetProperty("value").GetDecimal(),
                    figure.GetProperty("decimals").GetInt32()
                )
            )
            .Should()
            .BeEquivalentTo([(167_321_000m, -3), (45_653_000m, -3), (0.27m, 2)]);
    }

    [Fact]
    public async Task Undo_AfterACorrectionAndARefusal_RestoresEveryRow()
    {
        await FileThen();
        await FileLater();
        await FileRepurchases();
        var before = await Rows();

        await Settle(Both);
        (await Rows()).Should().NotBeEquivalentTo(before);
        (await Undo(Both)).Should().Be(3);

        (await Rows()).Should().BeEquivalentTo(before);
        (await Ledger()).Should().HaveCount(3).And.OnlyContain(row => row.EndedAt != null);
    }

    // The cover page of the quarter before proves the scale only where both reports were read and state one class.
    [Theory]
    [InlineData("one class", true)]
    [InlineData("several classes", false)]
    // Whatever day it ends on, a span is no cover page count.
    [InlineData("a span", false)]
    [InlineData("a span of one day", false)]
    public async Task Settle_CoverCountOfAnotherFiling_CorrectsOnlyFromADayAndOneClass(
        string cover,
        bool corrects
    )
    {
        var before = new Filing("0000950170-25-066231", new(2025, 5, 8));
        var day = new DateOnly(2025, 4, 30);
        await FileThen();
        await Add(
            before,
            ShareCountScale.CoverCount,
            "shares",
            cover == "a span" ? YearStart : day,
            day,
            167_361_851m,
            0,
            periodType: cover.StartsWith("a span") ? FactPeriodType.Duration : null
        );
        foreach (var filing in new[] { Then, before })
            DbContext.Add(
                new Document
                {
                    EquityIssuerId = _issuer.Id,
                    Content = new Equibles.Media.Data.Models.File(),
                    DocumentType = DocumentType.TenQ,
                    ReportingDate = filing.Filed,
                    ReportingForDate = HalfEnd,
                    AccessionNumber = filing.Accession,
                    XbrlStatus = XbrlCaptureStatus.Captured,
                    XbrlFactsVersion = 1,
                }
            );
        if (cover == "several classes")
        {
            DbContext.Add(
                new FinancialDimensionSet
                {
                    Key = "class-a",
                    Members =
                    [
                        new FinancialDimensionSetMember
                        {
                            DimensionSetKey = "class-a",
                            Axis = "us-gaap:StatementClassOfStockAxis",
                            Member = "us-gaap:CommonClassAMember",
                        },
                    ],
                }
            );
            await Add(
                before,
                ShareCountScale.CoverCount,
                "shares",
                day,
                day,
                100_000_000m,
                0,
                "class-a"
            );
        }
        await DbContext.SaveChangesAsync();

        await Settle(Both);

        (await Count(Then)).Should().Be(corrects ? 167_321_000m : null);
    }

    [Fact]
    public async Task Settle_OneFamily_LeavesTheOtherAsFiled()
    {
        await FileThen();
        await FileLater();
        await FileRepurchases();

        await Settle([ShareCountFamily.Repurchased]);

        (await Count(Then)).Should().Be(167_321m);
        (await Ledger())
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<ShareCountScaleDecision>(row =>
                row.Family == ShareCountFamily.Repurchased
                && row.Outcome == ShareCountScaleOutcome.Refused
                && row.FiledValue == 264_215_000m
            );
    }

    [Fact]
    public async Task Judge_WrongCount_ChangesNothing()
    {
        await FileThen();
        await FileLater();
        var before = await Rows();

        var verdicts = await Gate().Judge(_issuer.Id, CancellationToken.None);

        verdicts.Single(verdict => verdict.Stands).Proven.Should().Be(167_321_000m);
        (await Rows()).Should().BeEquivalentTo(before);
        (await Ledger()).Should().BeEmpty();
    }

    // The year to date less the half-year leaves 264,215 shares, and the price of the quarter speaks for them.
    private async Task FileRepurchases()
    {
        var start = new DateOnly(2026, 1, 1);
        var half = new DateOnly(2026, 6, 30);
        var third = new DateOnly(2026, 9, 30);
        var halfFiling = new Filing("0001628280-26-050640", new(2026, 7, 29));
        var thirdFiling = new Filing("0001628280-26-067949", new(2026, 10, 28));
        await Add(halfFiling, Repurchased, "shares", start, half, 256_875m, 0);
        await Add(thirdFiling, Repurchased, "shares", start, third, 521_090m, null);
        await Add(thirdFiling, Repurchased, "shares", half.AddDays(1), third, 264_215_000m, 0);
        await Add(
            thirdFiling,
            "StockRepurchasedDuringPeriodValue",
            "USD",
            half.AddDays(1),
            third,
            18_095_000m,
            -3
        );
        DbContext.Add(
            new EquityDailyStockPrice
            {
                EquityListingId = _issuer.Presentation.EquityListingId,
                SourceTicker = "ACAD",
                Date = new DateOnly(2026, 8, 14),
                Open = 68m,
                High = 68m,
                Low = 68m,
                Close = 68m,
                AdjustedClose = 68m,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private async Task File(
        Filing filing,
        params (string Tag, string Unit, decimal Value, int? Decimals)[] figures
    )
    {
        foreach (var (tag, unit, value, decimals) in figures)
            await Add(filing, tag, unit, YearStart, HalfEnd, value, decimals);
    }

    private async Task Add(
        Filing filing,
        string tag,
        string unit,
        DateOnly start,
        DateOnly end,
        decimal value,
        int? decimals,
        string dimensionsKey = "",
        FactPeriodType? periodType = null
    )
    {
        var taxonomy = tag == ShareCountScale.CoverCount ? FactTaxonomy.Dei : FactTaxonomy.UsGaap;
        var concept = await DbContext
            .Set<FinancialConcept>()
            .FirstOrDefaultAsync(c => c.Taxonomy == taxonomy && c.Tag == tag);
        if (concept == null)
        {
            concept = new FinancialConcept { Taxonomy = taxonomy, Tag = tag };
            DbContext.Add(concept);
        }
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = _issuer.Id,
                FinancialConceptId = concept.Id,
                Unit = unit,
                DimensionsKey = dimensionsKey,
                PeriodType =
                    periodType ?? (start == end ? FactPeriodType.Instant : FactPeriodType.Duration),
                PeriodStart = start,
                PeriodEnd = end,
                Value = value,
                Decimals = decimals,
                FiscalYear = end.Year,
                FiscalPeriod = SecFiscalPeriod.Q2,
                Form = DocumentType.TenQ,
                FiledDate = filing.Filed,
                AccessionNumber = filing.Accession,
                Source = FinancialFactSource.CompanyFacts,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private async Task<int> Settle(ShareCountFamily[] families, FinancialFact[] imported = null)
    {
        await using (await BalanceSheets().Hold(_issuer.Id, CancellationToken.None))
            return await Gate().Settle(_issuer.Id, families, CancellationToken.None, imported);
    }

    private async Task<int> Undo(ShareCountFamily[] families)
    {
        await using (await BalanceSheets().Hold(_issuer.Id, CancellationToken.None))
            return await Gate().Undo(_issuer.Id, families, CancellationToken.None);
    }

    private ShareCountScaleGate Gate() => new(Scopes(), NullLogger<ShareCountScaleGate>());

    private BalanceSheetRefusalGate BalanceSheets() =>
        new(Scopes(), NullLogger<BalanceSheetRefusalGate>());

    private IServiceScopeFactory Scopes() =>
        new ServiceCollection()
            .AddScoped(_ => Fixture.CreateDbContext())
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

    private async Task<FinancialFact> Fact(Filing filing)
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Set<FinancialFact>()
            .SingleOrDefaultAsync(fact =>
                fact.AccessionNumber == filing.Accession && fact.FinancialConcept.Tag == Basic
            );
    }

    private async Task<decimal?> Count(Filing filing) => (await Fact(filing))?.Value;

    private async Task<List<ShareCountScaleDecision>> Ledger()
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Set<ShareCountScaleDecision>().OrderBy(row => row.DecidedAt).ToListAsync();
    }

    // Everything of each fact but its own id, which a restored one gets anew.
    private async Task<List<object>> Rows()
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Set<FinancialFact>()
            .Select(fact =>
                (object)
                    new
                    {
                        fact.EquityIssuerId,
                        fact.FinancialConceptId,
                        fact.DocumentId,
                        fact.Unit,
                        fact.PeriodType,
                        fact.PeriodStart,
                        fact.PeriodEnd,
                        fact.Value,
                        fact.Decimals,
                        fact.FiscalYear,
                        fact.FiscalPeriod,
                        Form = fact.Form.Value,
                        fact.FiledDate,
                        fact.AccessionNumber,
                        fact.Frame,
                        fact.DimensionsKey,
                        fact.Source,
                    }
            )
            .ToListAsync();
    }
}
