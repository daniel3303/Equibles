using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Sec;

// The verdict write is a guarded ExecuteUpdate, which the InMemory provider cannot run.
[Collection(ParadeDbCollection.Name)]
public class SplitShareCountEvidenceReconcilerTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private SplitShareCountEvidenceReconciler Reconciler() =>
        new(
            new StockSplitRepository(DbContext),
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new PerShareComparativeReader(
                new FinancialFactRepository(DbContext),
                new FinancialConceptRepository(DbContext)
            )
        );

    private async Task<(
        EquityIssuer Issuer,
        StockSplit SpinOff,
        StockSplit UsFactor,
        StockSplit Milan
    )> SeedHoneywell(Guid? issuerId = null)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: issuerId ?? Guid.NewGuid(),
            Ticker: "HONX"
        );
        var cover = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
            Label = "Entity Common Stock, Shares Outstanding",
        };
        DbContext.AddRange(issuer, cover);
        await DbContext.SaveChangesAsync();

        FinancialFact Count(DateOnly asOf, DateOnly filed, decimal shares) =>
            new()
            {
                EquityIssuerId = issuer.Id,
                FinancialConceptId = cover.Id,
                Unit = "shares",
                Value = shares,
                PeriodType = FactPeriodType.Instant,
                PeriodStart = asOf,
                PeriodEnd = asOf,
                FiscalYear = asOf.Year,
                FiscalPeriod = SecFiscalPeriod.Q1,
                Form = DocumentType.TenQ,
                FiledDate = filed,
                AccessionNumber = $"0000773840-{filed:yyMMdd}",
                DimensionsKey = "",
            };
        StockSplit Split(
            DateOnly effective,
            decimal numerator,
            decimal denominator,
            bool presentation
        ) =>
            new()
            {
                EquityIssuerId = issuer.Id,
                EquityListingId = presentation ? issuer.Presentation.EquityListingId : null,
                PriceSeriesTicker = presentation ? "HONX" : "1HONX",
                EffectiveDate = effective,
                Numerator = numerator,
                Denominator = denominator,
                Source = StockSplitSource.ChartFeed,
            };

        var spinOff = Split(new DateOnly(2025, 10, 30), 1061m, 1000m, presentation: true);
        var usFactor = Split(new DateOnly(2026, 6, 29), 1907m, 2000m, presentation: true);
        var milan = Split(new DateOnly(2026, 6, 29), 1m, 2m, presentation: false);
        DbContext.AddRange(
            Count(new DateOnly(2025, 9, 30), new DateOnly(2025, 10, 23), 634_887_208m),
            Count(new DateOnly(2026, 1, 23), new DateOnly(2026, 2, 17), 635_675_701m),
            Count(new DateOnly(2026, 3, 31), new DateOnly(2026, 4, 23), 633_653_119m),
            Count(new DateOnly(2026, 6, 30), new DateOnly(2026, 7, 23), 316_940_010m),
            spinOff,
            usFactor,
            milan
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return (issuer, spinOff, usFactor, milan);
    }

    private async Task<StockSplit> Stored(StockSplit split) =>
        await DbContext.Set<StockSplit>().AsNoTracking().SingleAsync(row => row.Id == split.Id);

    [Fact]
    public async Task Reconcile_RecordsEachVerdictOnceAndAgainOnlyWhenItChanges()
    {
        var (_, spinOff, usFactor, milan) = await SeedHoneywell();

        (await Reconciler().Reconcile(CancellationToken.None)).Changed.Should().Be(3);

        (await Stored(spinOff))
            .ShareCountEvidence.Should()
            .Be(StockSplitShareCountEvidence.Contradicted);
        (await Stored(usFactor))
            .ShareCountEvidence.Should()
            .Be(StockSplitShareCountEvidence.Contradicted);
        var confirmed = await Stored(milan);
        confirmed.ShareCountEvidence.Should().Be(StockSplitShareCountEvidence.Confirmed);
        confirmed.ShareCountEvidenceAsOf.Should().Be(new DateOnly(2026, 6, 30));
        confirmed.ShareCountEvidenceTime.Should().NotBeNull();
        (await Reconciler().Reconcile(CancellationToken.None)).Changed.Should().Be(0);
    }

    private async Task<FinancialConcept> SeedCoverConcept()
    {
        var cover = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
            Label = "Entity Common Stock, Shares Outstanding",
        };
        DbContext.Add(cover);
        await DbContext.SaveChangesAsync();
        return cover;
    }

    private FinancialFact ClassCount(
        EquityIssuer issuer,
        FinancialConcept cover,
        DateOnly asOf,
        DateOnly filed,
        string member,
        decimal shares
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            FinancialConceptId = cover.Id,
            Unit = "shares",
            Value = shares,
            PeriodType = FactPeriodType.Instant,
            PeriodStart = asOf,
            PeriodEnd = asOf,
            FiscalYear = asOf.Year,
            FiscalPeriod = SecFiscalPeriod.Q1,
            Form = DocumentType.TenQ,
            FiledDate = filed,
            AccessionNumber = $"0001795250-{filed:yyMMdd}",
            DimensionsKey = Equibles.TestSupport.FinancialDimensionSeed.Key(
                DbContext,
                ("us-gaap:StatementClassOfStockAxis", member)
            ),
        };

    private static StockSplit ListedSplit(
        EquityIssuer issuer,
        string ticker,
        DateOnly effective,
        decimal numerator,
        decimal denominator
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = issuer.Presentation.EquityListingId,
            PriceSeriesTicker = ticker,
            EffectiveDate = effective,
            Numerator = numerator,
            Denominator = denominator,
            Source = StockSplitSource.ChartFeed,
        };

    [Fact]
    public async Task Reconcile_AMultiClassIssuer_IsJudgedOnItsPerClassCountSum()
    {
        // Dual-class filers state only per-class cover counts: Sphere's spin-off factor left both
        // classes unchanged, Alphabet's 20:1 multiplied all three.
        var cover = await SeedCoverConcept();
        var sphere = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SPHX");
        var alphabet = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "GOOX");
        DbContext.AddRange(sphere, alphabet);
        await DbContext.SaveChangesAsync();

        const string classA = "us-gaap:CommonClassAMember";
        const string classB = "us-gaap:CommonClassBMember";
        const string classC = "goog:CapitalClassCMember";
        var spinOff = ListedSplit(sphere, "SPHX", new DateOnly(2023, 4, 21), 2165m, 1000m);
        var twentyForOne = ListedSplit(alphabet, "GOOX", new DateOnly(2022, 7, 18), 20m, 1m);
        DateOnly sphereBefore = new(2023, 1, 31),
            sphereAfter = new(2023, 4, 28),
            alphabetBefore = new(2022, 4, 19),
            alphabetAfter = new(2022, 7, 19);
        DateOnly sphereFiledBefore = new(2023, 2, 9),
            sphereFiledAfter = new(2023, 5, 10),
            alphabetFiledBefore = new(2022, 4, 27),
            alphabetFiledAfter = new(2022, 7, 27);
        DbContext.AddRange(
            ClassCount(sphere, cover, sphereBefore, sphereFiledBefore, classA, 27_687_166m),
            ClassCount(sphere, cover, sphereBefore, sphereFiledBefore, classB, 6_866_754m),
            ClassCount(sphere, cover, sphereAfter, sphereFiledAfter, classA, 27_692_030m),
            ClassCount(sphere, cover, sphereAfter, sphereFiledAfter, classB, 6_866_754m),
            ClassCount(alphabet, cover, alphabetBefore, alphabetFiledBefore, classA, 300_754_904m),
            ClassCount(alphabet, cover, alphabetBefore, alphabetFiledBefore, classB, 44_576_938m),
            ClassCount(alphabet, cover, alphabetBefore, alphabetFiledBefore, classC, 315_639_479m),
            ClassCount(alphabet, cover, alphabetAfter, alphabetFiledAfter, classA, 5_996_000_000m),
            ClassCount(alphabet, cover, alphabetAfter, alphabetFiledAfter, classB, 883_000_000m),
            ClassCount(alphabet, cover, alphabetAfter, alphabetFiledAfter, classC, 6_302_000_000m),
            spinOff,
            twentyForOne
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await Reconciler().Reconcile(CancellationToken.None);

        var contradicted = await Stored(spinOff);
        contradicted.ShareCountEvidence.Should().Be(StockSplitShareCountEvidence.Contradicted);
        contradicted.ShareCountEvidenceAsOf.Should().Be(sphereAfter);
        var confirmed = await Stored(twentyForOne);
        confirmed.ShareCountEvidence.Should().Be(StockSplitShareCountEvidence.Confirmed);
        confirmed.ShareCountEvidenceAsOf.Should().Be(alphabetAfter);
    }

    [Fact]
    public async Task Reconcile_ACommonStockMemberBesideOtherMembers_CountsAsTheMainClass()
    {
        // Globalstar tags its common shares as us-gaap:CommonStockMember beside its preferred: read
        // as a roll-up and dropped, only the unchanged preferred is left, which would contradict
        // its real 1-for-15. A roll-up equals the members beside it; this one does not, so it is
        // the common class and the filing witnesses the split.
        var cover = await SeedCoverConcept();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "GSTX");
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();

        const string common = "us-gaap:CommonStockMember";
        const string preferred = "us-gaap:PreferredStockMember";
        var reverse = ListedSplit(issuer, "GSTX", new DateOnly(2025, 2, 11), 1m, 15m);
        DateOnly before = new(2024, 11, 1),
            after = new(2025, 2, 21);
        DateOnly filedBefore = new(2024, 11, 7),
            filedAfter = new(2025, 2, 28);
        DbContext.AddRange(
            ClassCount(issuer, cover, before, filedBefore, common, 1_892_373_380m),
            ClassCount(issuer, cover, before, filedBefore, preferred, 149_425m),
            ClassCount(issuer, cover, after, filedAfter, common, 126_442_716m),
            ClassCount(issuer, cover, after, filedAfter, preferred, 149_425m),
            reverse
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await Reconciler().Reconcile(CancellationToken.None);

        (await Stored(reverse))
            .ShareCountEvidence.Should()
            .Be(StockSplitShareCountEvidence.Confirmed);
    }

    // Preferred stock keeps its number through a reverse split of the common stock, so counted beside
    // it the cover pages would contradict a real one.
    [Fact]
    public async Task Reconcile_PreferredStockBesideTheCommon_DoesNotHideTheSplit()
    {
        var cover = await SeedCoverConcept();
        var preferredCount = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "PreferredStockSharesOutstanding",
        };
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "PREX");
        DbContext.AddRange(issuer, preferredCount);
        await DbContext.SaveChangesAsync();

        const string common = "us-gaap:CommonStockMember";
        const string preferred = "prex:SeriesAMember";
        var reverse = ListedSplit(issuer, "PREX", new DateOnly(2025, 2, 11), 1m, 10m);
        DateOnly before = new(2024, 11, 1),
            after = new(2025, 2, 21);
        DateOnly filedBefore = new(2024, 11, 7),
            filedAfter = new(2025, 2, 28);
        DbContext.AddRange(
            ClassCount(issuer, cover, before, filedBefore, common, 10_000_000m),
            ClassCount(issuer, cover, before, filedBefore, preferred, 40_000_000m),
            ClassCount(issuer, preferredCount, before, filedBefore, preferred, 40_000_000m),
            ClassCount(issuer, cover, after, filedAfter, common, 1_000_000m),
            ClassCount(issuer, cover, after, filedAfter, preferred, 40_000_000m),
            ClassCount(issuer, preferredCount, after, filedAfter, preferred, 40_000_000m),
            reverse
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await Reconciler().Reconcile(CancellationToken.None);

        (await Stored(reverse))
            .ShareCountEvidence.Should()
            .Be(StockSplitShareCountEvidence.Confirmed);
    }

    [Fact]
    public async Task Reconcile_AFilingThatDatesOneClassElsewhere_IsNoWitness()
    {
        // The first post-split 10-Q tags Class B a year early: Class A alone would read as an
        // unchanged count and contradict a real 2:1, so that filing is skipped for the next one.
        var cover = await SeedCoverConcept();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "DUAL");
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();

        const string classA = "us-gaap:CommonClassAMember";
        const string classB = "us-gaap:CommonClassBMember";
        var split = ListedSplit(issuer, "DUAL", new DateOnly(2024, 3, 15), 2m, 1m);
        DateOnly filedBefore = new(2024, 2, 5),
            filedMisdated = new(2024, 5, 6),
            filedNext = new(2024, 8, 5);
        DbContext.AddRange(
            ClassCount(issuer, cover, new DateOnly(2024, 1, 31), filedBefore, classA, 50_000_000m),
            ClassCount(issuer, cover, new DateOnly(2024, 1, 31), filedBefore, classB, 50_000_000m),
            ClassCount(
                issuer,
                cover,
                new DateOnly(2024, 4, 30),
                filedMisdated,
                classA,
                100_000_000m
            ),
            ClassCount(
                issuer,
                cover,
                new DateOnly(2023, 4, 30),
                filedMisdated,
                classB,
                100_000_000m
            ),
            ClassCount(issuer, cover, new DateOnly(2024, 7, 31), filedNext, classA, 100_000_000m),
            ClassCount(issuer, cover, new DateOnly(2024, 7, 31), filedNext, classB, 100_000_000m),
            split
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await Reconciler().Reconcile(CancellationToken.None);

        var judged = await Stored(split);
        judged.ShareCountEvidence.Should().Be(StockSplitShareCountEvidence.Confirmed);
        judged.ShareCountEvidenceAsOf.Should().Be(new DateOnly(2024, 7, 31));
    }

    // AstraZeneca as filed: the US line's receipts moved from half a share to one, EPS did not move.
    private async Task<StockSplit> SeedAstraZeneca()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "AZNX");
        var diluted = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = "DilutedEarningsLossPerShare",
        };
        DbContext.AddRange(issuer, diluted);
        await DbContext.SaveChangesAsync();

        FinancialFact Eps(DateOnly start, DateOnly end, DateOnly filed, decimal value) =>
            new()
            {
                EquityIssuerId = issuer.Id,
                FinancialConceptId = diluted.Id,
                Unit = "USD/shares",
                Value = value,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = start,
                PeriodEnd = end,
                FiscalYear = end.Year,
                FiscalPeriod = SecFiscalPeriod.Q2,
                Form = DocumentType.SixK,
                FiledDate = filed,
                AccessionNumber = $"0001104659-{filed:yyMMdd}",
                DimensionsKey = "",
            };
        var split = ListedSplit(issuer, "AZNX", new DateOnly(2026, 2, 2), 1m, 2m);
        DateOnly year = new(2025, 1, 1),
            quarter = new(2025, 4, 1),
            end = new(2025, 6, 30),
            filed = new(2025, 7, 29),
            refiled = new(2026, 7, 27);
        DbContext.AddRange(
            Eps(year, end, filed, 3.44m),
            Eps(quarter, end, filed, 1.57m),
            Eps(year, end, refiled, 3.44m),
            Eps(quarter, end, refiled, 1.57m),
            Eps(new DateOnly(2026, 1, 1), new DateOnly(2026, 6, 30), refiled, 3.58m),
            split
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return split;
    }

    [Fact]
    public async Task Reconcile_ComparativesTheEventLeftAlone_AreRecordedBesideTheShareCountVerdict()
    {
        var split = await SeedAstraZeneca();

        (await Reconciler().Reconcile(CancellationToken.None)).Changed.Should().Be(1);

        var judged = await Stored(split);
        judged.PerShareEvidence.Should().Be(StockSplitPerShareEvidence.Unmoved);
        judged.PerShareEvidenceAsOf.Should().Be(new DateOnly(2026, 7, 27));
        judged.PerShareEvidenceTime.Should().NotBeNull();
        // Holders' receipts really halved, so the verdict their readers use stays open.
        judged.ShareCountEvidence.Should().BeNull();
        (await Reconciler().Reconcile(CancellationToken.None)).Changed.Should().Be(0);
    }

    [Theory]
    [InlineData("dei:AdrMember")]
    [InlineData("lufax:AmericanDepositarySharesMember")]
    [InlineData("lufax:AdsMember")]
    public async Task Reconcile_FiguresOfOneShareClass_JudgeTheSplitAndAReceiptsDoNot(
        string receipt
    )
    {
        // Lufax tags EPS per class only: per ordinary share unchanged, per receipt times four.
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "LUFX");
        var diluted = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = "DilutedEarningsLossPerShare",
        };
        DbContext.AddRange(issuer, diluted);
        await DbContext.SaveChangesAsync();
        FinancialFact Eps(int year, DateOnly filed, string member, decimal value) =>
            new()
            {
                EquityIssuerId = issuer.Id,
                FinancialConceptId = diluted.Id,
                Unit = "CNY/shares",
                Value = value,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(year, 1, 1),
                PeriodEnd = new DateOnly(year, 12, 31),
                FiscalYear = year,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.TwentyF,
                FiledDate = filed,
                AccessionNumber = $"0001193125-{filed:yyMMdd}",
                DimensionsKey = Equibles.TestSupport.FinancialDimensionSeed.Key(
                    DbContext,
                    ("ifrs-full:ClassesOfShareCapitalAxis", member)
                ),
            };
        const string ordinary = "ifrs-full:OrdinarySharesMember";
        DateOnly filed = new(2023, 4, 7),
            refiled = new(2024, 4, 23);
        var split = ListedSplit(issuer, "LUFX", new DateOnly(2023, 12, 15), 1m, 4m);
        DbContext.AddRange(
            Eps(2021, filed, ordinary, 13.38m),
            Eps(2021, refiled, ordinary, 13.38m),
            Eps(2022, filed, ordinary, 7.58m),
            Eps(2022, refiled, ordinary, 7.58m),
            Eps(2023, refiled, ordinary, 0.77m),
            Eps(2021, filed, receipt, 6.69m),
            Eps(2021, refiled, receipt, 26.76m),
            Eps(2022, filed, receipt, 3.79m),
            Eps(2022, refiled, receipt, 15.16m),
            split
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await Reconciler().Reconcile(CancellationToken.None);

        (await Stored(split)).PerShareEvidence.Should().Be(StockSplitPerShareEvidence.Unmoved);
    }

    [Fact]
    public async Task ARevisedRatio_ClearsThePerShareVerdict()
    {
        var split = await SeedAstraZeneca();
        await Reconciler().Reconcile(CancellationToken.None);

        await DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "StockSplit" SET "Denominator" = 3 WHERE "Id" = {split.Id}"""
        );

        var revised = await Stored(split);
        revised.PerShareEvidence.Should().BeNull();
        revised.PerShareEvidenceAsOf.Should().BeNull();
        revised.PerShareEvidenceTime.Should().BeNull();
    }

    // The host that reads the reports owns this fact: a pass that finds no figure to judge leaves it standing.
    [Fact]
    public async Task DepositaryRatioOnly_OutlivesAPassAndEndsWithTheDefinition()
    {
        var split = await SeedAstraZeneca();
        var repository = new StockSplitRepository(DbContext);
        (await repository.SetDepositaryRatioOnly(await Stored(split), true, CancellationToken.None))
            .Should()
            .Be(1);

        await Reconciler().Reconcile(CancellationToken.None);
        (await Reconciler().Reconcile(CancellationToken.None)).Changed.Should().Be(0);
        var judged = await Stored(split);
        judged.DepositaryRatioOnly.Should().BeTrue();

        await DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "StockSplit" SET "Denominator" = 3 WHERE "Id" = {split.Id}"""
        );
        (await Stored(split)).DepositaryRatioOnly.Should().BeNull();
        // An answer to the ratio that stood before the revision is no answer to the new one.
        (await repository.SetDepositaryRatioOnly(judged, true, CancellationToken.None))
            .Should()
            .Be(0);
    }

    [Theory]
    [InlineData("ratio")]
    [InlineData("date")]
    [InlineData("source")]
    public async Task ARevisedDefinition_ClearsTheVerdictForEveryWriter(string revision)
    {
        var (_, _, _, milan) = await SeedHoneywell();
        await Reconciler().Reconcile(CancellationToken.None);

        await DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "StockSplit" SET
                "Denominator" = CASE WHEN {revision} = 'ratio' THEN 3 ELSE "Denominator" END,
                "EffectiveDate" = CASE WHEN {revision} = 'date' THEN "EffectiveDate" + 1 ELSE "EffectiveDate" END,
                "Source" = CASE WHEN {revision} = 'source' THEN 'External' ELSE "Source" END
            WHERE "Id" = {milan.Id}
            """
        );

        var revised = await Stored(milan);
        revised.ShareCountEvidence.Should().BeNull();
        revised.ShareCountEvidenceAsOf.Should().BeNull();
        revised.ShareCountEvidenceTime.Should().BeNull();
    }

    [Fact]
    public async Task Reconcile_AnIssuerTheDatabaseRefuses_DoesNotStopTheOthers()
    {
        // Issuers run in id order, so the refused one comes first and the other must still be judged.
        var (refused, _, _, _) = await SeedHoneywell(
            Guid.Parse("00000000-0000-0000-0000-000000000001")
        );
        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.Parse("ffffffff-0000-0000-0000-000000000001"),
            Ticker: "OTHR"
        );
        DbContext.Add(other);
        await DbContext.SaveChangesAsync();
        var otherSplit = new StockSplit
        {
            EquityIssuerId = other.Id,
            EquityListingId = other.Presentation.EquityListingId,
            PriceSeriesTicker = "OTHR",
            EffectiveDate = new DateOnly(2024, 6, 3),
            Numerator = 3m,
            Denominator = 1m,
            Source = StockSplitSource.Manual,
        };
        DbContext.Add(otherSplit);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var refuse = $"""
            CREATE FUNCTION refuse_issuer() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW."EquityIssuerId" = '{refused.Id}' THEN RAISE EXCEPTION 'refused'; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER "TR_Test_RefuseIssuer" BEFORE UPDATE ON "StockSplit"
                FOR EACH ROW EXECUTE FUNCTION refuse_issuer();
            """;
        await DbContext.Database.ExecuteSqlRawAsync(refuse);
        try
        {
            var pass = await Reconciler().Reconcile(CancellationToken.None);

            pass.Failures.Select(failure => failure.IssuerId).Should().Equal(refused.Id);
            pass.Changed.Should().Be(1);
            (await Stored(otherSplit))
                .ShareCountEvidence.Should()
                .Be(StockSplitShareCountEvidence.Confirmed);
        }
        finally
        {
            await DbContext.Database.ExecuteSqlRawAsync(
                """
                DROP TRIGGER "TR_Test_RefuseIssuer" ON "StockSplit";
                DROP FUNCTION refuse_issuer();
                """
            );
        }
    }

    [Fact]
    public async Task SetShareCountEvidence_ARowWhoseRatioChangedSinceItWasJudged_IsLeftAlone()
    {
        var (_, _, _, milan) = await SeedHoneywell();
        var judged = await Stored(milan);
        await DbContext
            .Set<StockSplit>()
            .Where(row => row.Id == milan.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Denominator, 3m));

        var written = await new StockSplitRepository(DbContext).SetShareCountEvidence(
            judged,
            StockSplitShareCountEvidence.Confirmed,
            new DateOnly(2026, 6, 30),
            DateTime.UtcNow,
            CancellationToken.None
        );

        written.Should().Be(0);
        (await Stored(milan)).ShareCountEvidence.Should().BeNull();
    }
}
