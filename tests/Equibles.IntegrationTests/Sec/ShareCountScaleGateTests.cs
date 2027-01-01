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
    private Task FileThen() =>
        File(
            Then,
            (Basic, "shares", 167_321m, 0),
            ("EarningsPerShareBasic", "USD/shares", 0.27m, 2),
            ("NetIncomeLoss", "USD", 45_653_000m, -3),
            (ShareCountScale.CoverCount, "shares", 168_712_220m, 0)
        );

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
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settle_CoverCountOfAnotherFiling_CorrectsOnlyAFilerOfOneClass(
        bool statesClasses
    )
    {
        var before = new Filing("0000950170-25-066231", new(2025, 5, 8));
        var day = new DateOnly(2025, 4, 30);
        await FileThen();
        await Add(before, ShareCountScale.CoverCount, "shares", day, day, 167_361_851m, 0);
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
        if (statesClasses)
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

        (await Count(Then)).Should().Be(statesClasses ? null : 167_321_000m);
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
        string dimensionsKey = ""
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
                PeriodType = FactPeriodType.Duration,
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

    private async Task<int> Settle(ShareCountFamily[] families)
    {
        await using (await BalanceSheets().Hold(_issuer.Id, CancellationToken.None))
            return await Gate().Settle(_issuer.Id, families, CancellationToken.None);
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
