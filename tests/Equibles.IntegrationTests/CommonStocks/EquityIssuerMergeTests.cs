using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.BusinessLogic.Merge;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;

namespace Equibles.IntegrationTests.CommonStocks;

[Collection(ParadeDbCollection.Name)]
public class EquityIssuerMergeTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string VenueSource = "https://example.org/venue/securities";

    private static EquityDirectoryListingInput HongKong() =>
        new()
        {
            Source = "venue-directory",
            SourceIssuerIdentifier = "security:09988",
            IssuerName = "BABA-W",
            SourceSecurityIdentifier = "09988",
            SourceListingIdentifier = "09988",
            Isin = "KYG017191142",
            RelatedIsins = ["KYG017191142"],
            Ticker = "09988",
            MarketIdentifierCode = "XHKG",
            MarketCountryCode = "HK",
            TradingCurrency = "HKD",
            QuoteUnitMultiplier = 1m,
            SourceUrl = VenueSource,
            PayloadJson = JsonConvert.SerializeObject(new { code = "09988", name = "BABA-W" }),
        };

    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .BuildServiceProvider();

    private EquityIssuerMergeManager Manager(params EquityReferenceRule[] rules) =>
        new(DbContext, new EquityIssuerRepository(DbContext), [new ExtraRules(rules)]);

    private sealed class ExtraRules(IEnumerable<EquityReferenceRule> rules) : IEquityReferenceRules
    {
        public IEnumerable<EquityReferenceRule> Rules { get; } = rules;
    }

    private async Task<EquityDirectorySourceRecord> Evidence()
    {
        var record = new EquityDirectorySourceRecord
        {
            Source = "gleif-isin",
            SourceRecordKey = "KYG017191142",
            PayloadHash = Guid.NewGuid().ToString("N"),
            PayloadJson = "{}",
        };
        DbContext.Add(record);
        await DbContext.SaveChangesAsync();
        return record;
    }

    private static EquityIssuerMergeRequest Request(
        Guid retired,
        Guid survivor,
        Guid evidence,
        bool execute = true
    ) =>
        new()
        {
            RetiredIssuerId = retired,
            SurvivingIssuerId = survivor,
            EvidenceKind = "gleif-related-isin",
            EvidenceSourceRecordIds = [evidence],
            MergedBy = "operator@example.org",
            WithdrawnFactPrefixes = ["VENUE-"],
            Execute = execute,
        };

    private static FinancialFact Fact(Guid issuer, FinancialConcept concept, string accession) =>
        new()
        {
            EquityIssuerId = issuer,
            FinancialConceptId = concept.Id,
            Unit = "CNY",
            Value = 1m,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(2025, 4, 1),
            PeriodEnd = new DateOnly(2026, 3, 31),
            FiscalYear = 2026,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TwentyF,
            FiledDate = new DateOnly(2026, 6, 26),
            AccessionNumber = accession,
            DimensionsKey = "",
        };

    // A secondary venue listing imported as its own issuer, beside the SEC filer it duplicates.
    private async Task<(Guid Retired, EquityIssuer Survivor, Guid Listing)> SeedDuplicate(
        ServiceProvider services
    )
    {
        var listingId = await new EquityDirectoryIdentityImporter(
            services.GetRequiredService<IServiceScopeFactory>()
        ).ImportListing(HongKong());
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BABA",
            Name: "Alibaba Group Holding Ltd",
            Cik: "0001577552",
            Cusip: "01609W102"
        );
        DbContext.Add(survivor);
        await DbContext.SaveChangesAsync();
        var retired = await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == listingId)
            .Select(listing => listing.Security.EquityIssuerId)
            .SingleAsync();
        return (retired, survivor, listingId);
    }

    [Fact]
    public async Task MergeFoldsTheHongKongDuplicateIntoTheSecIssuerAndKeepsEveryIdentity()
    {
        await using var services = Services();
        var (retired, survivor, listingId) = await SeedDuplicate(services);
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "Revenue" };
        var applied = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var dividend = new CashDividend
        {
            EquityIssuerId = retired,
            EquityListingId = listingId,
            Currency = "HKD",
            ExDate = new DateOnly(2026, 6, 12),
            AmountPerShare = 0.25m,
            Source = CashDividendSource.ChartFeed,
        };
        var split = new StockSplit
        {
            EquityIssuerId = retired,
            EquityListingId = listingId,
            PriceSeriesTicker = "09988",
            EffectiveDate = new DateOnly(2019, 7, 30),
            Numerator = 8m,
            Denominator = 1m,
            Source = StockSplitSource.ChartFeed,
            PriceAdjustmentAppliedTime = applied,
            ShareCountEvidence = StockSplitShareCountEvidence.Confirmed,
            ShareCountEvidenceAsOf = new DateOnly(2019, 9, 30),
            ShareCountEvidenceTime = applied,
            PerShareEvidence = StockSplitPerShareEvidence.Moved,
            PerShareEvidenceAsOf = new DateOnly(2020, 7, 9),
            PerShareEvidenceTime = applied,
            PriceHistoryEvidence = StockSplitPriceHistoryEvidence.Continuous,
            PriceHistoryEvidenceFrom = new DateOnly(2019, 1, 2),
            PriceHistoryEvidenceTo = new DateOnly(2026, 8, 25),
            PriceHistoryEvidenceTime = applied,
        };
        var retiredRow = await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == retired);
        retiredRow.LegalEntityIdentifier = "5493001NTNQJDH60PM02";
        retiredRow.Website = "https://www.example.org/";
        DbContext.Add(concept);
        DbContext.AddRange(
            dividend,
            split,
            new CompanyFilingSyncState { EquityIssuerId = retired, LastSyncedAt = applied },
            new CompanyFilingSyncState
            {
                EquityIssuerId = survivor.Id,
                LastSyncedAt = applied.AddDays(1),
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.Add(Fact(retired, concept, "VENUE-2026-0001"));
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();

        var report = await Manager().Merge(Request(retired, survivor.Id, evidence.Id));

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        report.WithdrawnFacts.Should().Be(1);
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityIssuer>().AnyAsync(row => row.Id == retired)).Should().BeFalse();
        var listing = await DbContext
            .Set<EquityListing>()
            .Include(row => row.Security)
            .SingleAsync(row => row.Id == listingId);
        listing.Security.EquityIssuerId.Should().Be(survivor.Id);
        var movedDividend = await DbContext
            .Set<CashDividend>()
            .SingleAsync(row => row.Id == dividend.Id);
        movedDividend.EquityIssuerId.Should().Be(survivor.Id);
        movedDividend.EquityListingId.Should().Be(listingId);
        var movedSplit = await DbContext.Set<StockSplit>().SingleAsync(row => row.Id == split.Id);
        movedSplit.EquityIssuerId.Should().Be(survivor.Id);
        movedSplit.PriceAdjustmentAppliedTime.Should().Be(applied);
        // Every verdict was judged while the retired issuer held the listing, so all are judged again.
        movedSplit.ShareCountEvidence.Should().BeNull();
        movedSplit.ShareCountEvidenceAsOf.Should().BeNull();
        movedSplit.ShareCountEvidenceTime.Should().BeNull();
        movedSplit.PerShareEvidence.Should().BeNull();
        movedSplit.PerShareEvidenceAsOf.Should().BeNull();
        movedSplit.PerShareEvidenceTime.Should().BeNull();
        movedSplit.PriceHistoryEvidence.Should().BeNull();
        movedSplit.PriceHistoryEvidenceFrom.Should().BeNull();
        movedSplit.PriceHistoryEvidenceTo.Should().BeNull();
        movedSplit.PriceHistoryEvidenceTime.Should().BeNull();
        (await DbContext.Set<CompanyFilingSyncState>().SingleAsync())
            .EquityIssuerId.Should()
            .Be(survivor.Id);
        (await DbContext.Set<FinancialFact>().AnyAsync()).Should().BeFalse();
        (
            await DbContext
                .Set<EquityIssuerSourceIdentifier>()
                .Where(row => row.Identifier == "security:09988")
                .Select(row => row.EquityIssuerId)
                .SingleAsync()
        )
            .Should()
            .Be(survivor.Id);
        var merged = await DbContext
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
            .SingleAsync(row => row.Id == survivor.Id);
        merged.Name.Should().Be("Alibaba Group Holding Ltd");
        merged.NameAliases.Should().Contain("BABA-W");
        merged.LegalEntityIdentifier.Should().Be("5493001NTNQJDH60PM02");
        merged.Website.Should().Be("https://www.example.org/");
        merged.Presentation.EquityListingId.Should().Be(survivor.Presentation.EquityListingId);
        var audit = await DbContext.Set<EquityIssuerMerge>().SingleAsync();
        audit.RetiredIssuerId.Should().Be(retired);
        audit.SurvivingIssuerId.Should().Be(survivor.Id);
        audit.EvidenceSourceRecordIds.Should().Equal(evidence.Id);
        audit.CustomerReferencesRepointedAt.Should().BeNull();
        System
            .Text.Json.JsonSerializer.Deserialize<EquityIssuerMergeReport>(audit.ReportJson)
            .Executed.Should()
            .BeTrue();

        // The next directory cycle resolves the same row to the survivor and leaves its SEC name alone.
        (
            await new EquityDirectoryIdentityImporter(
                services.GetRequiredService<IServiceScopeFactory>()
            ).ImportListing(HongKong())
        )
            .Should()
            .Be(listingId);
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == survivor.Id))
            .Name.Should()
            .Be("Alibaba Group Holding Ltd");
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(1);
    }

    // Beside the survivor's own figures the retired issuer's are withdrawn by report form, for a source whose
    // accessions carry no prefix; only the named form goes.
    [Fact]
    public async Task RetiredFiguresOnAWithdrawnFormLeaveTheSurvivorsAsTheOneSource()
    {
        await using var services = Services();
        var (retired, survivor, _) = await SeedDuplicate(services);
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "Revenue" };
        DbContext.Add(concept);
        await DbContext.SaveChangesAsync();
        var homeFact = Fact(retired, concept, "FILING-2026-0001");
        homeFact.Form = DocumentType.EsefAnnualReport;
        DbContext.AddRange(homeFact, Fact(survivor.Id, concept, "0001577552-26-000001"));
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();
        var request = Request(retired, survivor.Id, evidence.Id);

        var kept = await Manager().Merge(request);
        kept.Executed.Should().BeFalse("the retired figures would be a second governing source");

        var report = await Manager()
            .Merge(
                new EquityIssuerMergeRequest
                {
                    RetiredIssuerId = request.RetiredIssuerId,
                    SurvivingIssuerId = request.SurvivingIssuerId,
                    EvidenceKind = request.EvidenceKind,
                    EvidenceSourceRecordIds = request.EvidenceSourceRecordIds,
                    MergedBy = request.MergedBy,
                    WithdrawnFactForms = [DocumentType.EsefAnnualReport.Value],
                    Execute = true,
                }
            );

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        report.WithdrawnFacts.Should().Be(1);
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<FinancialFact>().SingleAsync())
            .AccessionNumber.Should()
            .Be("0001577552-26-000001");
    }

    // A survivor whose own figures stopped governs only the periods they state: the retired issuer's figures of
    // those periods are withdrawn, its later ones follow, and a covered one the withdrawals did not name refuses.
    [Fact]
    public async Task ABoundedWithdrawalKeepsTheRetiredFiguresAfterTheSurvivorsRange()
    {
        await using var services = Services();
        var (retired, survivor, _) = await SeedDuplicate(services);
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "Revenue" };
        DbContext.Add(concept);
        await DbContext.SaveChangesAsync();
        var covered = Fact(retired, concept, "VENUE-2024-0001");
        var own = Fact(survivor.Id, concept, "0001577552-24-000001");
        foreach (var fact in new[] { covered, own })
        {
            fact.PeriodStart = new DateOnly(2023, 4, 1);
            fact.PeriodEnd = new DateOnly(2024, 3, 31);
            fact.FiscalYear = 2024;
        }
        DbContext.AddRange(covered, own, Fact(retired, concept, "VENUE-2026-0001"));
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();
        EquityIssuerMergeRequest Bounded(string prefix) =>
            new()
            {
                RetiredIssuerId = retired,
                SurvivingIssuerId = survivor.Id,
                EvidenceKind = "gleif-related-isin",
                EvidenceSourceRecordIds = [evidence.Id],
                MergedBy = "operator@example.org",
                WithdrawnFactPrefixes = [prefix],
                SurvivorFiguresGovernThrough = new DateOnly(2024, 3, 31),
                Execute = true,
            };

        var unnamed = await Manager().Merge(Bounded("OTHER-"));
        unnamed
            .Executed.Should()
            .BeFalse("a covered figure the withdrawals did not name would follow into the range");

        var report = await Manager().Merge(Bounded("VENUE-"));

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        report.WithdrawnFacts.Should().Be(1);
        DbContext.ChangeTracker.Clear();
        (
            await DbContext
                .Set<FinancialFact>()
                .Where(fact => fact.EquityIssuerId == survivor.Id)
                .Select(fact => fact.AccessionNumber)
                .OrderBy(accession => accession)
                .ToListAsync()
        )
            .Should()
            .Equal("0001577552-24-000001", "VENUE-2026-0001");
    }

    // A US registration that supplied no figures takes the home issuer's, with the fiscal year end they were
    // labelled against; they stay the company's one source.
    [Fact]
    public async Task FiguresFollowTheMergeIntoASurvivorThatHoldsNone()
    {
        await using var services = Services();
        var (retired, survivor, _) = await SeedDuplicate(services);
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "Revenue" };
        DbContext.Add(concept);
        await DbContext.SaveChangesAsync();
        var homeFact = Fact(retired, concept, "FILING-2026-0001");
        homeFact.Form = DocumentType.EsefAnnualReport;
        DbContext.Add(homeFact);
        await DbContext.SaveChangesAsync();
        await DbContext
            .Set<EquityIssuer>()
            .Where(row => row.Id == retired)
            .ExecuteUpdateAsync(setter =>
                setter
                    .SetProperty(row => row.LegalEntityIdentifier, HomeLei)
                    .SetProperty(row => row.FiscalYearEndMonth, 3)
                    .SetProperty(row => row.FiscalYearEndDay, 31)
            );
        await DbContext
            .Set<EquityIssuer>()
            .Where(row => row.Id == survivor.Id)
            .ExecuteUpdateAsync(setter =>
                setter
                    .SetProperty(row => row.FiscalYearEndMonth, 3)
                    .SetProperty(row => row.FiscalYearEndDay, 30)
            );
        var evidence = await Evidence();

        var report = await Manager().Merge(Request(retired, survivor.Id, evidence.Id));

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        report.WithdrawnFacts.Should().Be(0);
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<FinancialFact>().SingleAsync())
            .EquityIssuerId.Should()
            .Be(survivor.Id);
        var stored = await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == survivor.Id);
        stored.FiscalYearEndMonth.Should().Be(3);
        stored.FiscalYearEndDay.Should().Be(31);

        // The home report source keeps feeding the company under its home market, until its CIK supplies figures.
        var candidates = await EsefCandidates();
        candidates.Should().ContainKey(HomeLei).WhoseValue.MarketCountryCode.Should().Be("HK");
        DbContext.Add(Fact(survivor.Id, concept, "SEC-2026-0001"));
        await DbContext.SaveChangesAsync();
        (await EsefCandidates()).Should().NotContainKey(HomeLei);
    }

    // The naming labels the figures, so it follows them, and always whole: the value, who settled it and what the
    // annual reports say come from one issuer. One the survivor's own disclosures settled stays, a voided one included.
    [Theory]
    [InlineData(true, FiscalYearNamingSource.AnnualReports, true)]
    [InlineData(true, FiscalYearNamingSource.CompanyDisclosures, false)]
    [InlineData(false, FiscalYearNamingSource.AnnualReports, false)]
    public async Task TheFiscalYearNamingComesWholeFromOneIssuer(
        bool figuresFollow,
        FiscalYearNamingSource survivorSource,
        bool takesTheRetiredNaming
    )
    {
        await using var services = Services();
        var (retired, survivor, _) = await SeedDuplicate(services);
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "Revenue" };
        DbContext.Add(concept);
        await DbContext.SaveChangesAsync();
        // The merge request withdraws the retired figures filed under the venue's prefix.
        DbContext.Add(
            Fact(retired, concept, figuresFollow ? "FILING-2026-0001" : "VENUE-2026-0001")
        );
        var retiredRow = await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == retired);
        retiredRow.FiscalYearLabelOffset = -1;
        retiredRow.FiscalYearLabelOffsetSource = FiscalYearNamingSource.CompanyDisclosures;
        retiredRow.FilingMajorityFiscalYearLabelOffset = -1;
        survivor.FiscalYearLabelOffsetSource = survivorSource;
        survivor.FilingFiscalYearLabelOffset = 0;
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();

        var report = await Manager().Merge(Request(retired, survivor.Id, evidence.Id));

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        DbContext.ChangeTracker.Clear();
        var stored = await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == survivor.Id);
        (int?, FiscalYearNamingSource?, int?, int?) expected = takesTheRetiredNaming
            ? (-1, FiscalYearNamingSource.CompanyDisclosures, null, -1)
            : (null, survivorSource, 0, null);
        (
            stored.FiscalYearLabelOffset,
            stored.FiscalYearLabelOffsetSource,
            stored.FilingFiscalYearLabelOffset,
            stored.FilingMajorityFiscalYearLabelOffset
        )
            .Should()
            .Be(expected);
    }

    private const string HomeLei = "5493001KJTIIGC8Y1R12";

    private Task<
        Dictionary<string, EsefReportImportService.EsefCandidateIssuer>
    > EsefCandidates() =>
        new EsefReportImportService(
            null,
            new EquityIssuerRepository(DbContext),
            new FinancialFactRepository(DbContext),
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null
        ).LoadCandidateIssuers(CancellationToken.None);

    [Fact]
    public async Task Merge_MovedRegistration_LosesProofEvenWhenItsFilingMovesWithIt()
    {
        await using var services = Services();
        var (retired, survivor, _) = await SeedDuplicate(services);
        var filing = CoverFilingSeed.Create(retired, "0001577552-26-000001", 27);
        DbContext.Add(filing);
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = retired,
                TradingSymbol = "BABA",
                Title = "Common",
                FiledDate = filing.ReportingDate,
                AccessionNumber = filing.AccessionNumber,
                FullTitleDocumentId = filing.Id,
                FullTitleXbrlContentId = filing.XbrlContentId,
            }
        );
        var evidence = await Evidence();

        var report = await Manager().Merge(Request(retired, survivor.Id, evidence.Id));

        report.IsClean.Should().BeTrue();
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<Document>().SingleAsync()).EquityIssuerId.Should().Be(survivor.Id);
        var row = await DbContext.Set<IssuerSecurityRegistration>().SingleAsync();
        row.EquityIssuerId.Should().Be(survivor.Id);
        row.FullTitleDocumentId.Should().BeNull();
        row.FullTitleXbrlContentId.Should().BeNull();
    }

    [Fact]
    public async Task PreviewReportsTheMergeAndWritesNothing()
    {
        await using var services = Services();
        var (retired, survivor, _) = await SeedDuplicate(services);
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "Revenue" };
        DbContext.Add(concept);
        await DbContext.SaveChangesAsync();
        DbContext.Add(Fact(retired, concept, "VENUE-2026-0001"));
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();

        var report = await Manager()
            .Merge(Request(retired, survivor.Id, evidence.Id, execute: false));

        report.IsClean.Should().BeTrue();
        report.Executed.Should().BeFalse();
        report.WithdrawnFacts.Should().Be(1);
        report
            .Changes.Should()
            .Contain(change => change.Table == "EquitySecurity" && change.Moved == 1);
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityIssuer>().AnyAsync(row => row.Id == retired)).Should().BeTrue();
        (await DbContext.Set<FinancialFact>().CountAsync()).Should().Be(1);
        (await DbContext.Set<EquityIssuerMerge>().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData("sec-filer")]
    [InlineData("governing-fact")]
    [InlineData("duplicate-registration")]
    [InlineData("no-evidence")]
    [InlineData("different-lei")]
    [InlineData("secondary-cik")]
    [InlineData("self-merge")]
    [InlineData("blank-prefix")]
    [InlineData("issuer-level-dividend")]
    public async Task AnUnsafeMergeIsRefusedAndRolledBack(string defect)
    {
        await using var services = Services();
        var (retired, survivor, listingId) = await SeedDuplicate(services);
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "Revenue" };
        DbContext.Add(concept);
        await DbContext.SaveChangesAsync();
        DbContext.Add(
            Fact(
                retired,
                concept,
                defect is "governing-fact" or "blank-prefix"
                    ? "FILING-2026-0001"
                    : "VENUE-2026-0001"
            )
        );
        // A retired fact no prefix withdraws refuses only beside the survivor's own figures.
        if (defect is "governing-fact" or "blank-prefix")
            DbContext.Add(Fact(survivor.Id, concept, "SURVIVOR-2026-0001"));
        if (defect == "duplicate-registration")
        {
            foreach (var issuer in new[] { retired, survivor.Id })
                DbContext.Add(
                    new IssuerSecurityRegistration
                    {
                        EquityIssuerId = issuer,
                        TradingSymbol = "BABA",
                        Title = "American depositary shares",
                        FiledDate = new DateOnly(2026, 6, 26),
                    }
                );
        }
        if (defect == "issuer-level-dividend")
            DbContext.Add(
                new CashDividend
                {
                    EquityIssuerId = retired,
                    Currency = "HKD",
                    ExDate = new DateOnly(2026, 6, 12),
                    AmountPerShare = 0.25m,
                    Source = CashDividendSource.ChartFeed,
                }
            );
        await DbContext.SaveChangesAsync();
        if (defect is "sec-filer" or "different-lei" or "secondary-cik")
        {
            var row = await DbContext
                .Set<EquityIssuer>()
                .SingleAsync(issuer => issuer.Id == retired);
            if (defect == "sec-filer")
                row.Cik = "0000000001";
            else if (defect == "secondary-cik")
                row.SecondaryCiks = ["0000000002"];
            else
            {
                row.LegalEntityIdentifier = "5493001NTNQJDH60PM02";
                (
                    await DbContext
                        .Set<EquityIssuer>()
                        .SingleAsync(issuer => issuer.Id == survivor.Id)
                ).LegalEntityIdentifier = "529900T8BM49AURSDO55";
            }
            await DbContext.SaveChangesAsync();
        }
        var evidence = await Evidence();
        var request = Request(retired, defect == "self-merge" ? retired : survivor.Id, evidence.Id);
        if (defect == "blank-prefix")
            request = new EquityIssuerMergeRequest
            {
                RetiredIssuerId = retired,
                SurvivingIssuerId = survivor.Id,
                EvidenceKind = request.EvidenceKind,
                EvidenceSourceRecordIds = request.EvidenceSourceRecordIds,
                MergedBy = request.MergedBy,
                WithdrawnFactPrefixes = [""],
                Execute = true,
            };
        if (defect == "no-evidence")
            request = new EquityIssuerMergeRequest
            {
                RetiredIssuerId = retired,
                SurvivingIssuerId = survivor.Id,
                EvidenceKind = request.EvidenceKind,
                EvidenceSourceRecordIds = [Guid.NewGuid()],
                MergedBy = request.MergedBy,
                WithdrawnFactPrefixes = request.WithdrawnFactPrefixes,
                Execute = true,
            };

        var report = await Manager().Merge(request);

        report.Refusals.Should().NotBeEmpty();
        if (defect == "self-merge")
            report.Refusals.Should().Contain(reason => reason.Contains("into itself"));
        report.Executed.Should().BeFalse();
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityIssuer>().AnyAsync(row => row.Id == retired)).Should().BeTrue();
        (await DbContext.Set<FinancialFact>().CountAsync(row => row.EquityIssuerId == retired))
            .Should()
            .Be(1);
        (
            await DbContext
                .Set<EquityListing>()
                .Where(row => row.Id == listingId)
                .Select(row => row.Security.EquityIssuerId)
                .SingleAsync()
        )
            .Should()
            .Be(retired);
        (await DbContext.Set<EquityIssuerMerge>().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task AMergeNeverDiscardsTheCallersPendingChanges()
    {
        DbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "PEND", Name: "Pending")
        );

        var merge = () => Manager().Merge(Request(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));

        await merge.Should().ThrowAsync<InvalidOperationException>();
        DbContext.ChangeTracker.HasChanges().Should().BeTrue();
    }

    [Fact]
    public async Task ChainedMergesPointEveryAuditRowAtTheLastSurvivor()
    {
        var first = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "AAA", Name: "First");
        var second = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "BBB", Name: "Second");
        var third = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CCC", Name: "Third");
        DbContext.AddRange(first, second, third);
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();

        (await Manager().Merge(Request(first.Id, second.Id, evidence.Id)))
            .Refusals.Should()
            .BeEmpty();
        (await Manager().Merge(Request(second.Id, third.Id, evidence.Id)))
            .Refusals.Should()
            .BeEmpty();

        DbContext.ChangeTracker.Clear();
        (
            await DbContext
                .Set<EquityIssuerMerge>()
                .Select(row => row.SurvivingIssuerId)
                .ToListAsync()
        )
            .Should()
            .Equal(third.Id, third.Id);
        (await DbContext.Set<EquityIssuer>().SingleAsync())
            .NameAliases.Should()
            .Contain(["First", "Second"]);
    }

    // The retired book's revision is above the survivor's, so a moved one could never be overwritten.
    // A CUSIP rescan names the owner of a number beside its own issuer, in a list.
    [Fact]
    public async Task ARescanNamingTheRetiredIssuer_ShowsItsNoticeOnTheSurvivor()
    {
        var evidence = await Evidence();
        var retired = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OLD", Name: "Retired");
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "NEW", Name: "Kept");
        var requester = Guid.NewGuid();
        DbContext.AddRange(
            retired,
            survivor,
            new HoldingsCusipRescan
            {
                EquityIssuerId = requester,
                AffectedIssuerIds = [requester, retired.Id],
            },
            new RealtimeSweepState
            {
                WorkerName = HoldingsImportCoverage.SweepWorkerName,
                SweptThrough = DateOnly.FromDateTime(DateTime.UtcNow),
            }
        );
        await DbContext.SaveChangesAsync();
        var coverage = new HoldingsImportCoverage(
            new HoldingsImportFailureRepository(DbContext),
            new ProcessedDataSetRepository(DbContext),
            new RealtimeSweepStateRepository(DbContext),
            new HoldingsCusipRescanRepository(DbContext)
        );
        (await coverage.GetIncompleteReason(default, survivor.Id)).Should().BeNull();

        var report = await Manager().Merge(Request(retired.Id, survivor.Id, evidence.Id));

        report.Executed.Should().BeTrue(string.Join("; ", report.Refusals));
        (await coverage.GetIncompleteReason(default, survivor.Id))
            .Should()
            .Contain("being reconciled");
        (await DbContext.Set<HoldingsCusipRescan>().AsNoTracking().SingleAsync())
            .AffectedIssuerIds.Should()
            .Equal(requester, survivor.Id);
    }

    // A verdict weighs a number against its issuer's main share, which the merge replaces. What proved
    // an alias stays true of the number.
    [Fact]
    public async Task ARetiredIssuersVerdictsAreDroppedAndItsAliasesKeepTheirProof()
    {
        var retired = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OLD", Name: "Old");
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "NEW", Name: "New");
        DbContext.AddRange(
            retired,
            survivor,
            new CusipHandoverVerdict
            {
                EquityIssuerId = retired.Id,
                ListedTicker = "OLDER",
                Cusip = "000001100",
                Verdict = CusipHandoverOutcome.Proven,
            },
            new EquityIssuerCusipAlias
            {
                EquityIssuerId = retired.Id,
                Cusip = "000001100",
                FirstSettledOn = new(2018, 1, 2),
                LastSettledOn = new(2019, 12, 31),
                ProofKind = CusipHandoverProof.OwnRecord,
                RuleVersion = 1,
            }
        );
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();

        var report = await Manager().Merge(Request(retired.Id, survivor.Id, evidence.Id));

        report.Refusals.Should().BeEmpty();
        (await DbContext.Set<CusipHandoverVerdict>().AnyAsync()).Should().BeFalse();
        var alias = await DbContext.Set<EquityIssuerCusipAlias>().AsNoTracking().SingleAsync();
        alias.EquityIssuerId.Should().Be(survivor.Id);
        alias.FirstSettledOn.Should().Be(new DateOnly(2018, 1, 2));
        alias.LastSettledOn.Should().Be(new DateOnly(2019, 12, 31));
        alias.ProofKind.Should().Be(CusipHandoverProof.OwnRecord);
        alias.RuleVersion.Should().Be(1);
    }

    [Fact]
    public async Task AReplacedLinesClaimFollowsItsCompanyAndStillNamesTheSuccessor()
    {
        await using var services = Services();
        var (retired, survivor, listingId) = await SeedDuplicate(services);
        var on = new DateOnly(2026, 11, 24);
        DbContext.Add(
            new EquityListingSuccession
            {
                MarketIdentifierCode = "XHKG",
                ReplacedIsin = "KYG017191068",
                Ticker = "01688",
                EquityListingId = listingId,
                SuccessorIsin = "KYG017191142",
                EquityIssuerId = retired,
                Evidence = EquityListingSuccessionEvidence.ExchangeNotice,
                EvidenceSource = VenueSource,
                EffectiveOn = on,
            }
        );
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();

        var report = await Manager().Merge(Request(retired, survivor.Id, evidence.Id));

        report.Refusals.Should().BeEmpty();
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityListingSuccession>().SingleAsync())
            .EquityIssuerId.Should()
            .Be(survivor.Id);
        (await new EquityIssuerRepository(DbContext).FindReplacedListing("XHKG:01688"))
            .Should()
            .Be(new ReplacedListing("XHKG:01688", "XHKG:09988", on));
    }

    [Fact]
    public async Task ACandidateOfTheRetiredIssuerIsDroppedAndTheSurvivorKeepsItsOwn()
    {
        var retired = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OLD", Name: "Old");
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "NEW", Name: "New");
        CusipHandoverCandidate Candidate(EquityIssuer issuer, string cusip) =>
            new()
            {
                EquityIssuerId = issuer.Id,
                Cusip = cusip,
                Symbol = "OLD",
            };
        var kept = Candidate(survivor, "000001100");
        var dropped = Candidate(retired, "000002100");
        DbContext.AddRange(retired, survivor, kept, Candidate(retired, "000001100"), dropped);
        await DbContext.SaveChangesAsync();
        DbContext.Add(
            new CusipHolderContinuity { CandidateId = dropped.Id, ComparedCusip = "000009100" }
        );
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();

        var report = await Manager().Merge(Request(retired.Id, survivor.Id, evidence.Id));

        report.Refusals.Should().BeEmpty();
        (await DbContext.Set<CusipHolderContinuity>().CountAsync()).Should().Be(0);
        // The next pass offers the survivor whatever its merged evidence leads to.
        (await DbContext.Set<CusipHandoverCandidate>().AsNoTracking().ToListAsync())
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(kept.Id);
    }

    [Fact]
    public async Task WhatAFilingStatesOfAnExchangeFollowsTheSurvivor()
    {
        var retired = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OLD", Name: "Old");
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "NEW", Name: "New");
        CusipReorgExchangeEvidence Reading(EquityIssuer issuer, string accession) =>
            new()
            {
                EquityIssuerId = issuer.Id,
                Cusip = "000001100",
                PredecessorCik = "1000002",
                AccessionNumber = accession,
                Form = "8-K",
                FiledDate = new(2022, 10, 3),
            };
        var kept = Reading(survivor, "0001000001-22-000001");
        var moved = Reading(retired, "0001000001-22-000002");
        DbContext.AddRange(
            retired,
            survivor,
            kept,
            moved,
            Reading(retired, "0001000001-22-000001")
        );
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();

        var report = await Manager().Merge(Request(retired.Id, survivor.Id, evidence.Id));

        report.Refusals.Should().BeEmpty();
        (
            await DbContext
                .Set<CusipReorgExchangeEvidence>()
                .AsNoTracking()
                .Where(row => row.EquityIssuerId == survivor.Id)
                .Select(row => row.Id)
                .ToListAsync()
        )
            .Should()
            .BeEquivalentTo([kept.Id, moved.Id]);
    }

    // Both issuers can have watched one number. The survivor's row stays, unless only the other is watched.
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public async Task AWatchedNumberFollowsItsIssuerAndOneOfTwoRowsForItStays(
        bool isSurvivorsActive,
        bool isRetiredActive,
        bool keepsTheSurvivors
    )
    {
        var retired = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OLD", Name: "Old");
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "NEW", Name: "New");
        LateCusipSeries Series(EquityIssuer issuer, string cusip, bool isActive) =>
            new()
            {
                EquityIssuerId = issuer.Id,
                Cusip = cusip,
                IsActive = isActive,
                ChainStatus = LateCusipChainStatus.Complete,
            };
        LateCusipQuarter Quarter(LateCusipSeries series) =>
            new() { SeriesId = series.Id, ReportDate = new(2026, 6, 30) };
        var alone = Series(retired, "000002100", isActive: true);
        var untouched = Series(survivor, "000003100", isActive: true);
        var survivors = Series(survivor, "000001100", isSurvivorsActive);
        var retireds = Series(retired, "000001100", isRetiredActive);
        DbContext.AddRange(retired, survivor, alone, untouched, survivors, retireds);
        DbContext.AddRange(Quarter(alone), Quarter(survivors), Quarter(retireds));
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();

        var report = await Manager().Merge(Request(retired.Id, survivor.Id, evidence.Id));

        report.Refusals.Should().BeEmpty();
        var kept = keepsTheSurvivors ? survivors : retireds;
        (await DbContext.Set<LateCusipSeries>().AsNoTracking().ToListAsync())
            .Select(row => (row.Id, row.EquityIssuerId, row.DecisionVersion))
            .Should()
            .BeEquivalentTo([
                (alone.Id, survivor.Id, 2L),
                (untouched.Id, survivor.Id, 1L),
                (kept.Id, survivor.Id, 2L),
            ]);
        (await DbContext.Set<LateCusipQuarter>().Select(row => row.SeriesId).ToListAsync())
            .Should()
            .BeEquivalentTo([alone.Id, kept.Id]);
    }

    [Fact]
    public async Task ARetiredQuarterBookIsDroppedAndTheSurvivorsIsBuiltFromTheMovedPositions()
    {
        var quarter = new DateOnly(2026, 6, 30);
        var retired = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OLD", Name: "Old");
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "NEW", Name: "New");
        var holder = new InstitutionalHolder { Cik = "0000000042", Name = "Holder" };
        var position = new InstitutionalHolding
        {
            EquityIssuerId = retired.Id,
            InstitutionalHolder = holder,
            ReportDate = quarter,
            FilingDate = quarter.AddDays(30),
            FilingType = FilingType.Form13F,
            ShareType = ShareType.Shares,
            Shares = 100,
            Value = 1_000,
            AccessionNumber = "0000000042-26-000001",
        };
        DbContext.AddRange(retired, survivor, holder, position);
        DbContext.Add(new AumQuarterlySnapshot { ReportDate = quarter, StockCount = 1 });
        DbContext.Add(
            new StockQuarterlyActivity { EquityIssuerId = retired.Id, ReportDate = quarter }
        );
        await DbContext.SaveChangesAsync();
        foreach (var shares in new[] { 200, 300, 400 })
        {
            position.Shares = shares;
            await DbContext.SaveChangesAsync();
        }
        var books = new Stock13FQuarterSummaryRepository(DbContext);
        (await books.RefreshBatch(4, CancellationToken.None)).Published.Should().Be(1);
        var evidence = await Evidence();

        var report = await Manager().Merge(Request(retired.Id, survivor.Id, evidence.Id));

        report.Refusals.Should().BeEmpty();
        (await DbContext.Set<Stock13FQuarterSummary>().CountAsync()).Should().Be(0);
        (await books.RefreshBatch(4, CancellationToken.None)).Published.Should().Be(1);
        (await books.ReadCurrent(survivor.Id, [quarter], CancellationToken.None))
            .Should()
            .ContainSingle()
            .Which.Shares.Should()
            .Equal(400);
    }

    [Theory]
    [InlineData("keep-survivor")]
    [InlineData("prefer-retired")]
    [InlineData("prefer-retired-two-matches")]
    [InlineData("no-rule")]
    [InlineData("no-dependent-rekey")]
    [InlineData("unruled-column")]
    public async Task DuplicateRowsFollowTheSurvivorOnlyUnderAKeepSurvivorRule(string variant)
    {
        var retired = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OLD", Name: "Old");
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "NEW", Name: "New");
        DbContext.AddRange(retired, survivor);
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();
        Guid duplicate = Guid.NewGuid(),
            kept = Guid.NewGuid(),
            unique = Guid.NewGuid();
        Guid child = Guid.NewGuid(),
            retiredSoft = Guid.NewGuid(),
            keptSoft = Guid.NewGuid();
        await DbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE "MergeProbeParent" ("Id" uuid PRIMARY KEY,
                "EquityIssuerId" uuid NOT NULL REFERENCES "EquityIssuer" ("Id"), "Url" text NOT NULL,
                UNIQUE ("EquityIssuerId", "Url"));
            CREATE TABLE "MergeProbeChild" ("Id" uuid PRIMARY KEY,
                "ParentId" uuid NOT NULL REFERENCES "MergeProbeParent" ("Id"));
            CREATE TABLE "MergeProbeSoft" ("Id" uuid PRIMARY KEY, "ParentKey" uuid NOT NULL UNIQUE);
            CREATE TABLE "MergeProbeLoose" ("Id" uuid PRIMARY KEY, "EquityIssuerId" uuid NOT NULL);
            """
        );
        try
        {
            await DbContext.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO "MergeProbeParent" VALUES ({duplicate}, {retired.Id}, 'a'), ({kept}, {survivor.Id}, 'a'),
                    ({unique}, {retired.Id}, 'b');
                INSERT INTO "MergeProbeChild" VALUES ({child}, {duplicate});
                INSERT INTO "MergeProbeSoft" VALUES ({retiredSoft}, {duplicate}), ({keptSoft}, {kept});
                """
            );
            if (variant == "unruled-column")
                await DbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO \"MergeProbeLoose\" VALUES ({Guid.NewGuid()}, {retired.Id})"
                );
            // A second unique index puts both retired rows on the survivor's one row.
            if (variant == "prefer-retired-two-matches")
            {
                await DbContext.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE \"MergeProbeParent\" ADD COLUMN \"Code\" text; "
                        + "CREATE UNIQUE INDEX \"IX_MergeProbeParent_Code\" ON \"MergeProbeParent\" (\"EquityIssuerId\", \"Code\");"
                );
                await DbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE \"MergeProbeParent\" SET \"Code\" = 'x' WHERE \"Id\" IN ({kept}, {unique})"
                );
            }
            var rules = variant switch
            {
                "no-rule" => [],
                _ => new[]
                {
                    new EquityReferenceRule("MergeProbeParent")
                    {
                        OnCollision = EquityReferenceCollision.KeepSurvivor,
                        RekeyDependents = variant != "no-dependent-rekey",
                        SoftReferences = [new EquityColumnReference("MergeProbeSoft", "ParentKey")],
                        // Only the retired row meets it, so the survivor's row gives way.
                        PreferRetiredWhere = variant.StartsWith("prefer-retired")
                            ? $"\"Id\" = '{duplicate}'"
                            : null,
                    },
                    new EquityReferenceRule("MergeProbeSoft")
                    {
                        OnCollision = EquityReferenceCollision.KeepSurvivor,
                    },
                },
            };

            var report = await Manager(rules).Merge(Request(retired.Id, survivor.Id, evidence.Id));

            var parents = await DbContext
                .Database.SqlQueryRaw<Guid>(
                    "SELECT \"EquityIssuerId\" AS \"Value\" FROM \"MergeProbeParent\" ORDER BY \"Url\", \"EquityIssuerId\""
                )
                .ToListAsync();
            var childParent = await DbContext
                .Database.SqlQueryRaw<Guid>(
                    "SELECT \"ParentId\" AS \"Value\" FROM \"MergeProbeChild\""
                )
                .SingleAsync();
            var softRows = await DbContext
                .Database.SqlQueryRaw<Guid>("SELECT \"Id\" AS \"Value\" FROM \"MergeProbeSoft\"")
                .ToListAsync();
            if (variant == "keep-survivor")
            {
                report.Refusals.Should().BeEmpty();
                report
                    .Remaps.Should()
                    .Equal(
                        new EquityKeyRemap("MergeProbeSoft", retiredSoft, keptSoft),
                        new EquityKeyRemap("MergeProbeParent", duplicate, kept)
                    );
                parents.Should().Equal(survivor.Id, survivor.Id);
                childParent.Should().Be(kept);
                softRows.Should().Equal(keptSoft);
            }
            else if (variant == "prefer-retired")
            {
                // The survivor's row and its soft row go; the retired row, its child and its soft row move.
                report.Refusals.Should().BeEmpty();
                report
                    .Remaps.Should()
                    .Equal(
                        new EquityKeyRemap("MergeProbeSoft", keptSoft, retiredSoft),
                        new EquityKeyRemap("MergeProbeParent", kept, duplicate)
                    );
                parents.Should().Equal(survivor.Id, survivor.Id);
                childParent.Should().Be(duplicate);
                softRows.Should().Equal(retiredSoft);
                (
                    await DbContext
                        .Database.SqlQueryRaw<Guid>(
                            "SELECT \"Id\" AS \"Value\" FROM \"MergeProbeParent\" WHERE \"Url\" = 'a'"
                        )
                        .SingleAsync()
                )
                    .Should()
                    .Be(duplicate);
            }
            else
            {
                report
                    .Refusals.Should()
                    .ContainSingle()
                    .Which.Should()
                    .Contain(
                        variant switch
                        {
                            "unruled-column" => "MergeProbeLoose",
                            "prefer-retired-two-matches" =>
                                "two retired rows duplicate one survivor row",
                            _ => "MergeProbeParent",
                        }
                    );
                report.Executed.Should().BeFalse();
                parents.Should().HaveCount(3);
                childParent.Should().Be(duplicate);
                softRows.Should().HaveCount(2);
            }
        }
        finally
        {
            await DbContext.Database.ExecuteSqlRawAsync(
                """
                DROP TABLE "MergeProbeLoose"; DROP TABLE "MergeProbeSoft";
                DROP TABLE "MergeProbeChild"; DROP TABLE "MergeProbeParent";
                """
            );
        }
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("nulls-not-distinct")]
    [InlineData("expression")]
    public async Task UniqueIndexPredicatesAndExpressionsDecideWhatCollides(string variant)
    {
        var retired = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OLD", Name: "Old");
        var survivor = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "NEW", Name: "New");
        DbContext.AddRange(retired, survivor);
        await DbContext.SaveChangesAsync();
        var evidence = await Evidence();
        var index = variant switch
        {
            "partial" =>
                "CREATE UNIQUE INDEX \"IX_MergeProbeScoped\" ON \"MergeProbeScoped\" (\"EquityIssuerId\", \"Code\") WHERE \"Active\"",
            "nulls-not-distinct" =>
                "CREATE UNIQUE INDEX \"IX_MergeProbeScoped\" ON \"MergeProbeScoped\" (\"EquityIssuerId\", \"Code\") NULLS NOT DISTINCT",
            _ =>
                "CREATE UNIQUE INDEX \"IX_MergeProbeScoped\" ON \"MergeProbeScoped\" (\"EquityIssuerId\", lower(\"Code\"))",
        };
        await DbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE "MergeProbeScoped" ("Id" uuid PRIMARY KEY,
                "EquityIssuerId" uuid NOT NULL REFERENCES "EquityIssuer" ("Id"), "Code" text, "Active" boolean NOT NULL);
            """ + index
        );
        try
        {
            // Partial: only the survivor's row is inside the predicate, so the retired row is no duplicate.
            var code = variant == "nulls-not-distinct" ? null : "a";
            await DbContext.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO "MergeProbeScoped" VALUES ({Guid.NewGuid()}, {retired.Id}, {code}, false),
                    ({Guid.NewGuid()}, {survivor.Id}, {code}, true);
                """
            );

            var report = await Manager().Merge(Request(retired.Id, survivor.Id, evidence.Id));

            var owners = await DbContext
                .Database.SqlQueryRaw<Guid>(
                    "SELECT \"EquityIssuerId\" AS \"Value\" FROM \"MergeProbeScoped\""
                )
                .ToListAsync();
            if (variant == "partial")
            {
                report.Refusals.Should().BeEmpty();
                owners.Should().Equal(survivor.Id, survivor.Id);
            }
            else
            {
                report
                    .Refusals.Should()
                    .ContainSingle()
                    .Which.Should()
                    .Contain(
                        variant == "expression"
                            ? "uses an expression"
                            : "duplicate the survivor's on a unique key"
                    );
                owners.Should().BeEquivalentTo([retired.Id, survivor.Id]);
            }
        }
        finally
        {
            await DbContext.Database.ExecuteSqlRawAsync("DROP TABLE \"MergeProbeScoped\"");
        }
    }
}
