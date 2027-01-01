using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A 10-Q that CMS Energy files for itself and Consumers Energy (0000811156-26-000032, unchanged in
/// TestAssets/Sec/CombinedCovers), stored under each: every company ends with its own figures,
/// whatever Company Facts lists them under and whichever copy or lane runs first.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public partial class CoRegistrantFiguresTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Accession = "0000811156-26-000032";
    private const decimal ParentAssets = 41_683_000_000m;
    private const decimal OwnAssets = 39_204_000_000m;
    private const long ParentShares = 306_000_000;
    private static readonly DateOnly Filed = new(2026, 10, 27);
    private static readonly DateOnly ReportDate = new(2026, 9, 30);

    private readonly List<EquiblesFinancialDbContext> _contexts = [];

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_SharedFiling_LeavesEachCompanyItsOwnFigures(bool subsidiaryFirst)
    {
        var (parent, subsidiary) = await SeedCompanies();
        var parentCopy = await SeedCopy(parent);
        var subsidiaryCopy = await SeedCopy(subsidiary);
        // What production held: Company Facts listed the parent's totals under the subsidiary's CIK.
        await Import(subsidiary, ParentFigures());
        (await Assets(subsidiary)).Should().BeEmpty("the shared cover has not been read yet");
        await SeedFact(subsidiary, subsidiaryCopy, FinancialFactSource.CompanyFacts, ParentAssets);
        await SeedFact(parent, parentCopy, FinancialFactSource.CompanyFacts, ParentAssets);

        foreach (
            var copy in subsidiaryFirst
                ? new[] { subsidiaryCopy, parentCopy }
                : [parentCopy, subsidiaryCopy]
        )
            await Extract(copy);

        (await Assets(subsidiary)).Should().Equal((OwnAssets, FinancialFactSource.FilingXbrl));
        (await Assets(parent)).Should().Equal((ParentAssets, FinancialFactSource.CompanyFacts));
        await using var db = fixture.CreateDbContext();
        var legalEntities = await db.Set<FinancialFact>()
            .Where(fact => fact.EquityIssuerId == subsidiary)
            .Where(fact =>
                db.Set<FinancialDimensionSetMember>()
                    .Any(member =>
                        member.DimensionSetKey == fact.DimensionsKey
                        && member.Axis == "dei:LegalEntityAxis"
                    )
            )
            .CountAsync();
        legalEntities.Should().Be(0);
        (
            await db.Set<IssuerCoverStatement>()
                .Where(row => row.EquityIssuerId == subsidiary)
                .Select(row => new { row.RegistrantRole, row.RegistrantMember })
                .SingleAsync()
        )
            .Should()
            .Be(
                new
                {
                    RegistrantRole = FilingRegistrantRole.CoRegistrant,
                    RegistrantMember = "cms:ConsumersEnergyCompanyMember",
                }
            );
        (await FilesAsCoRegistrant(subsidiary)).Should().BeTrue();
        (await FilesAsCoRegistrant(parent)).Should().BeNull();
    }

    // One pass over what three replays owe: both copies of a shared filing, a European report whose per-share currency
    // is in doubt, and one also parked by the older refusal rules. Each is read once whatever it is due for.
    [Fact]
    public async Task Sweep_SharedFilingBesideEuropeanReplays_ReadsEachDueDocumentOnce()
    {
        var (parent, subsidiary) = await SeedCompanies();
        var parentCopy = await SeedCopy(parent);
        var subsidiaryCopy = await SeedCopy(subsidiary);
        await SetAttempts(parentCopy, 27, 3, 27);
        await SetAttempts(subsidiaryCopy, 27, Document.MaxXbrlFactsAttempts, 27);
        var currency = await SeedEuropean("549300JUGBT2EH17X827", "AED/shares");
        await SetAttempts(currency, 26, 3, 26);
        var both = await SeedEuropean("724500OUE3PCA809DZ79", "AED/shares");
        await SetAttempts(both, 23, Document.MaxXbrlFactsAttempts, 25);
        var unrelated = await SeedEuropean("213800V2R9WMMZASKK57", null);
        await SetAttempts(unrelated, 27, 3, 27);
        var completed = await SeedEuropean("549300QNQPXVRXGXOX56", "AED/shares");
        await SetAttempts(completed, 28, 0, 28);
        var unshared = await SeedCopy(subsidiary, accession: "0000201533-26-000009");
        await SetAttempts(unshared, 27, 3, 27);
        var reads = new List<Guid>();

        await Sweep(reads);
        await Sweep(reads);

        await using var db = fixture.CreateDbContext();
        var documents = await db.Set<Document>().ToDictionaryAsync(row => row.Id);
        Guid[] due = [parentCopy, subsidiaryCopy, currency, both];
        reads.Should().BeEquivalentTo(due.Select(id => documents[id].XbrlContentId.Value));
        foreach (var id in due)
            (documents[id].XbrlFactsVersion, documents[id].XbrlFactsAttempts)
                .Should()
                .Be((XbrlFactExtractionService.CurrentVersion, 0));
        foreach (var id in new[] { unrelated, unshared })
            (
                documents[id].XbrlFactsVersion,
                documents[id].XbrlFactsAttempts,
                documents[id].XbrlFactsAttemptVersion
            )
                .Should()
                .Be((27, 3, 27));
        (await Assets(subsidiary)).Should().Equal((OwnAssets, FinancialFactSource.FilingXbrl));
        var units = await db.Set<FinancialFact>()
            .Where(fact =>
                (fact.DocumentId == currency || fact.DocumentId == both)
                && fact.FinancialConcept.Tag == EsefPerShareReport.BasicEps
            )
            .Select(fact => fact.Unit)
            .ToListAsync();
        units.Should().Equal("EUR/shares", "EUR/shares");
    }

    // The import waits for a shared filing's cover whether or not the other company's copy has an envelope, so the
    // sweep has to read the copy that has one.
    [Theory]
    [InlineData(XbrlCaptureStatus.NotChecked, false)]
    [InlineData(XbrlCaptureStatus.NotPresent, false)]
    [InlineData(XbrlCaptureStatus.NotPresent, true)]
    public async Task Sweep_OnlyOneCopyCaptured_ReadsItAndRemovesTheParentsFigures(
        XbrlCaptureStatus otherStatus,
        bool parentCaptured
    )
    {
        var (parent, subsidiary) = await SeedCompanies();
        var captured = await SeedCopy(parentCaptured ? parent : subsidiary);
        var other = await SeedCopy(parentCaptured ? subsidiary : parent, status: otherStatus);
        await SeedFact(
            subsidiary,
            parentCaptured ? other : captured,
            FinancialFactSource.CompanyFacts,
            ParentAssets
        );
        await Import(subsidiary, ParentFigures());
        (await Assets(subsidiary)).Should().Equal((ParentAssets, FinancialFactSource.CompanyFacts));
        await KeepCalendarOfLastRead(subsidiary);
        var reads = new List<Guid>();

        await Sweep(reads);
        await Import(subsidiary, ParentFigures());
        await Sweep(reads);

        reads.Should().ContainSingle();
        (await Assets(subsidiary))
            .Should()
            .Equal(
                parentCaptured
                    ? Array.Empty<(decimal, FinancialFactSource)>()
                    : [(OwnAssets, FinancialFactSource.FilingXbrl)]
            );
        (await FilesAsCoRegistrant(subsidiary)).Should().BeTrue();
    }

    [Fact]
    public async Task ExtractAndImport_Again_ChangeNothing()
    {
        var (parent, subsidiary) = await SeedCompanies();
        var parentCopy = await SeedCopy(parent);
        var subsidiaryCopy = await SeedCopy(subsidiary);
        await Extract(parentCopy);
        await Extract(subsidiaryCopy);
        var first = await Snapshot(subsidiary);
        first.Should().NotBeEmpty();

        // The import names the accession, which would otherwise count as Company Facts superseding the fills.
        await Import(subsidiary, ParentFigures());
        await Extract(subsidiaryCopy);
        await Import(subsidiary, ParentFigures());

        (await Snapshot(subsidiary)).Should().Equal(first);
    }

    [Fact]
    public async Task Extract_WithoutItsOwnBalanceSheetAtTheReportDate_StoresNothing()
    {
        var (parent, subsidiary) = await SeedCompanies();
        await SeedCopy(parent);
        var subsidiaryCopy = await SeedCopy(subsidiary, reportDate: ReportDate.AddDays(1));
        await SeedFact(subsidiary, subsidiaryCopy, FinancialFactSource.CompanyFacts, ParentAssets);

        await Extract(subsidiaryCopy);

        (await Snapshot(subsidiary)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_RefusedCompanyFacts_ResetOnlyTheLiveCopy(bool archived)
    {
        const string archiveEvidence = "archive-1:1:0:-";
        var (parent, subsidiary) = await SeedCompanies(subsidiaryActive: !archived);
        var subsidiaryCopy = await SeedCopy(subsidiary);
        var version = XbrlFactExtractionService.RegistrantReplayVersion;
        await SetAttempts(subsidiaryCopy, version, 0, version);
        if (archived)
        {
            await using var archiveDb = fixture.CreateDbContext();
            archiveDb.Add(
                new SecArchiveDocument
                {
                    DocumentId = subsidiaryCopy,
                    AccessionNumber = Accession,
                    FilingDate = Filed,
                    Form = "10-Q",
                    FilerCik = "201533",
                }
            );
            await archiveDb.SaveChangesAsync();
            await archiveDb
                .Set<Document>()
                .Where(copy => copy.Id == subsidiaryCopy)
                .ExecuteUpdateAsync(setters =>
                    setters.SetProperty(
                        copy => copy.XbrlCalendarEvidenceFingerprint,
                        archiveEvidence
                    )
                );
            var due = await ArchivedReportExtraction
                .SelectDue(archiveDb)
                .Select(report => report.Document.Id)
                .ToListAsync();
            due.Should().Equal(subsidiaryCopy);
        }
        await SetAttempts(subsidiaryCopy, version, Document.MaxXbrlFactsAttempts, version);
        await using var db = fixture.CreateDbContext();
        (await ArchivedReportExtraction.SelectDue(db).AnyAsync()).Should().BeFalse();

        var parentCopy = await SeedCopy(parent);
        // The importer links Company Facts rows to live copies only.
        await SeedFact(
            subsidiary,
            archived ? null : subsidiaryCopy,
            FinancialFactSource.CompanyFacts,
            ParentAssets
        );
        await Extract(parentCopy);

        await Import(subsidiary, ParentFigures());

        (await Assets(subsidiary)).Should().BeEmpty();
        var copy = await db.Set<Document>().AsNoTracking().SingleAsync(d => d.Id == subsidiaryCopy);
        using var assertions = new AssertionScope();
        copy.XbrlFactsAttemptVersion.Should().Be(version);
        copy.XbrlFactsVersion.Should()
            .Be(archived ? version : XbrlFactExtractionService.CoverRestatementVersion);
        copy.XbrlFactsAttempts.Should().Be(archived ? Document.MaxXbrlFactsAttempts : 0);
        copy.XbrlCalendarEvidenceFingerprint.Should().Be(archived ? archiveEvidence : null);
        (await ArchivedReportExtraction.SelectDue(db).AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(FinancialFactSource.CompanyFacts, false)]
    [InlineData(FinancialFactSource.FilingXbrl, false)]
    [InlineData(FinancialFactSource.ExchangeDisclosure, true)]
    [InlineData(FinancialFactSource.ReportedStatement, true)]
    public async Task Extract_SharedFiling_RemovesOnlyRefusalsFromOwnedSources(
        FinancialFactSource source,
        bool keepRefusal
    )
    {
        var (parent, subsidiary) = await SeedCompanies();
        await SeedCopy(parent);
        var subsidiaryCopy = await SeedCopy(subsidiary);
        await SeedFact(subsidiary, subsidiaryCopy, source, ParentAssets);
        var refusal = await MoveFactToRefusalLedger(subsidiary);
        var expected = keepRefusal
            ? new[]
            {
                new
                {
                    refusal.Id,
                    refusal.Source,
                    refusal.Value,
                },
            }
            : [];

        await using var db = fixture.CreateDbContext();
        for (var read = 0; read < 2; read++)
        {
            await Extract(subsidiaryCopy);

            (await Assets(subsidiary)).Should().Equal((OwnAssets, FinancialFactSource.FilingXbrl));
            var stored = await db.Set<FinancialFactRefusal>()
                .Where(row => row.EquityIssuerId == subsidiary && row.AccessionNumber == Accession)
                .Select(row => new
                {
                    row.Id,
                    row.Source,
                    row.Value,
                })
                .ToListAsync();
            stored.Should().BeEquivalentTo(expected);
        }
    }

    [Theory]
    [InlineData(false, false, 0L, 0d)]
    [InlineData(false, true, 0L, 0d)]
    [InlineData(true, true, ParentShares, 1_000d)]
    public async Task Import_CompanyWithoutACopyOfItsOwn_RefusesWhatTheFilersCoverSettles(
        bool laterStandalone,
        bool ledgerOnly,
        long expectedShares,
        double expectedCap
    )
    {
        var (parent, subsidiary) = await SeedCompanies();
        var parentCopy = await SeedCopy(parent);
        await SeedFact(subsidiary, null, FinancialFactSource.CompanyFacts, ParentAssets);

        await Import(subsidiary, ParentFigures());
        (await Assets(subsidiary)).Should().HaveCount(1, "an unread cover changes nothing stored");

        if (laterStandalone)
            await SeedLaterStandaloneCover(subsidiary);
        if (ledgerOnly)
            await MoveFactToRefusalLedger(subsidiary);
        await Extract(parentCopy);
        await Import(subsidiary, ParentFigures());
        (await Assets(subsidiary)).Should().BeEmpty();
        (await FilesAsCoRegistrant(subsidiary)).Should().Be(laterStandalone ? null : true);
        (await LineFigures(subsidiary)).Should().Be((expectedShares, expectedCap));

        await Import(parent, ParentFigures());
        (await Assets(parent)).Should().Equal((ParentAssets, FinancialFactSource.CompanyFacts));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Import_SharedAnnualReport_UsesOnlyEligibleFiscalYearEvidence(
        bool filerKnown,
        bool hasRecordedYearEnd
    )
    {
        const string accession = "0001193125-26-157013";
        const string tag = "RevenueFromContractWithCustomerExcludingAssessedTax";
        var filed = new DateOnly(2026, 4, 15);
        var periodEnd = new DateOnly(2025, 12, 31);
        var envelope = await System.IO.File.ReadAllBytesAsync(
            Path.Combine("TestAssets", "Sec", "CombinedCovers", "sotherly-10k-2025.htm.gz")
        );
        var parent = EquityIssuerSeed.Create(Ticker: "SOHO", Cik: "1301236");
        var subsidiary = EquityIssuerSeed.Create(
            Ticker: "SOHOB",
            Cik: "1313536",
            FiscalYearEndMonth: hasRecordedYearEnd ? 12 : null,
            FiscalYearEndDay: hasRecordedYearEnd ? 31 : null
        );
        if (hasRecordedYearEnd)
        {
            subsidiary.FiscalYearLabelOffset = -1;
            subsidiary.FiscalYearLabelOffsetSource = FiscalYearNamingSource.AnnualReports;
            subsidiary.FilingFiscalYearLabelOffset = -1;
            subsidiary.FilingMajorityFiscalYearLabelOffset = -1;
        }
        var document = new Document
        {
            EquityIssuerId = parent.Id,
            Content = Stored("primary-doc", [0x20]),
            AccessionNumber = accession,
            DocumentType = DocumentType.TenK,
            ReportingDate = filed,
            ReportingForDate = periodEnd,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = Stored("xbrl-envelope", envelope),
        };
        await using var db = fixture.CreateDbContext();
        db.AddRange(parent, subsidiary);
        await db.SaveChangesAsync();

        // Replay the REIT's consolidated annual revenue as Company Facts under the partnership's CIK.
        var annualRevenue = new InlineXbrlParser()
            .Parse(System.Text.Encoding.UTF8.GetString(GzipCompressor.Decompress(envelope)))
            .Single(fact =>
                fact.Taxonomy == "us-gaap"
                && fact.Tag == tag
                && fact.Unit == "USD"
                && fact.Dimensions.Count == 0
                && fact.PeriodStart == new DateOnly(2025, 1, 1)
                && fact.PeriodEnd == periodEnd
            );
        var values = new List<CompanyFactValue>
        {
            new()
            {
                Start = annualRevenue.PeriodStart,
                End = annualRevenue.PeriodEnd,
                Val = annualRevenue.Value,
                Accn = accession,
                Fy = 2025,
                Fp = "FY",
                Form = "10-K",
                Filed = filed,
            },
        };
        var response = new CompanyFactsResponse
        {
            Facts = new()
            {
                ["us-gaap"] = new()
                {
                    [tag] = new CompanyFactConcept
                    {
                        Label = "Revenue",
                        Units = new() { ["USD"] = values },
                    },
                },
            },
        };
        const string ownAccession = "0001313536-27-000001";
        if (!hasRecordedYearEnd)
        {
            await Import(subsidiary.Id, response);
            await db.Entry(subsidiary).ReloadAsync();
            subsidiary.FiscalYearEndMonth.Should().BeNull();
            (await ImportedAccessions()).Should().Equal(accession);
            values.Add(
                new CompanyFactValue
                {
                    Start = new DateOnly(2026, 1, 1),
                    End = new DateOnly(2026, 12, 31),
                    Val = 25_000_000m,
                    Accn = ownAccession,
                    Fy = 2026,
                    Fp = "FY",
                    Form = "10-K",
                    Filed = new DateOnly(2027, 4, 15),
                }
            );
        }
        if (filerKnown)
        {
            db.Add(document);
            await db.SaveChangesAsync();
            await Extract(document.Id);
        }

        await Import(subsidiary.Id, response);

        await db.Entry(subsidiary).ReloadAsync();
        subsidiary.FilesAsCoRegistrant.Should().Be(filerKnown ? true : null);
        if (!hasRecordedYearEnd)
        {
            (subsidiary.FiscalYearEndMonth, subsidiary.FiscalYearEndDay)
                .Should()
                .Be(filerKnown ? ((int?)null, (int?)null) : (12, 31));
            subsidiary.FiscalYearEndFromReports.Should().Be(!filerKnown);
            (await ImportedAccessions())
                .Should()
                .BeEquivalentTo(filerKnown ? [ownAccession] : new[] { ownAccession, accession });
            return;
        }

        subsidiary.FiscalYearLabelOffsetSource.Should().Be(FiscalYearNamingSource.AnnualReports);
        subsidiary.FiscalYearLabelOffset.Should().Be(filerKnown ? -1 : 0);
        subsidiary.FilingFiscalYearLabelOffset.Should().Be(filerKnown ? -1 : 0);
        subsidiary.FilingMajorityFiscalYearLabelOffset.Should().Be(filerKnown ? -1 : null);
        FiscalYearLabel.For(periodEnd.Year, subsidiary).Should().Be(filerKnown ? 2024 : 2025);

        Task<List<string>> ImportedAccessions() =>
            db.Set<FinancialFact>()
                .Where(fact =>
                    fact.EquityIssuerId == subsidiary.Id
                    && fact.Source == FinancialFactSource.CompanyFacts
                )
                .Select(fact => fact.AccessionNumber)
                .Distinct()
                .ToListAsync();
    }

    [Theory]
    [InlineData(ListedSecurityType.Unknown, true, 0)]
    [InlineData(ListedSecurityType.CommonShares, true, 84_108_789)]
    [InlineData(ListedSecurityType.CommonShares, false, 0)]
    public async Task Import_CoRegistrantsLine_KeepsACountOnlyUnderItsOwnCommonTitle(
        ListedSecurityType title,
        bool hasOwnFigures,
        long shares
    )
    {
        // The line starts with the parent's count and a market cap built on it.
        var (parent, subsidiary) = await SeedCompanies(title);
        await SeedCopy(parent);
        var reportDate = hasOwnFigures ? ReportDate : ReportDate.AddDays(1);
        await Extract(await SeedCopy(subsidiary, reportDate));

        await Import(subsidiary, ParentFigures());
        (await LineFigures(subsidiary)).Should().Be((shares, 0d));
    }

    // Company Facts states the parent's cover count under the shared accession. A fill gives way to such a count, a
    // subsidiary's own one never does.
    [Fact]
    public async Task Extract_CompanyFactsStatesACoverCountOfTheFiling_KeepsTheSubsidiarysOwn()
    {
        var (parent, subsidiary) = await SeedCompanies(ListedSecurityType.CommonShares);
        await SeedCopy(parent);
        var copy = await SeedCopy(subsidiary);
        await SeedFact(
            subsidiary,
            copy,
            FinancialFactSource.CompanyFacts,
            ParentShares,
            FactTaxonomy.Dei,
            "EntityCommonStockSharesOutstanding",
            "shares"
        );

        await Extract(copy);
        await Import(subsidiary, ParentFigures());

        await using var db = fixture.CreateDbContext();
        var counts = await db.Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == subsidiary
                && fact.DimensionsKey == ""
                && fact.FinancialConcept.Tag == "EntityCommonStockSharesOutstanding"
            )
            .Select(fact => new { fact.Value, fact.Source })
            .ToListAsync();
        counts.Should().Equal(new { Value = 84_108_789m, Source = FinancialFactSource.FilingXbrl });
    }

    [Fact]
    public async Task Import_NewlyProvenCoRegistrantWithOlderFacts_ClearsAnUnprovenCommonCount()
    {
        var (parent, subsidiary) = await SeedCompanies(ListedSecurityType.CommonShares);
        await Extract(await SeedCopy(parent));
        var response = ParentFigures();
        var assets = response.Facts["us-gaap"]["Assets"];
        assets
            .Units["USD"]
            .Add(
                new CompanyFactValue
                {
                    End = ReportDate.AddMonths(-3),
                    Val = OwnAssets,
                    Accn = "0000201533-26-000001",
                    Fy = 2026,
                    Fp = "Q2",
                    Form = "10-Q",
                    Filed = Filed.AddMonths(-3),
                }
            );

        await Import(subsidiary, response);

        (await FilesAsCoRegistrant(subsidiary)).Should().BeTrue();
        (await Snapshot(subsidiary))
            .Select(fact => (fact.Item2, fact.Item3))
            .Should()
            .Equal((OwnAssets, FinancialFactSource.CompanyFacts));
        (await LineFigures(subsidiary)).Should().Be((0L, 0d));
    }

    // Before its shared filing was known as the parent's, the subsidiary held the parent's share figures: two US
    // counts as filed, a loss per share negated and another withheld. Neither the store nor the ledger may bring one
    // back.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParentsNegatedAndWithheldShareFigures_LeaveTheSubsidiaryForGood(
        bool ownCopy
    )
    {
        var (parent, subsidiary) = await SeedCompanies();
        await Import(subsidiary, ParentShareFigures());
        (await ShareRefusals(subsidiary))
            .Should()
            .BeEquivalentTo([
                (BasicEps, 2m, nameof(FiledShareRule.CorrectedLossPerShare)),
                (DilutedEps, 0.6m, nameof(FiledShareRule.UnprovenLossPerShare)),
            ]);
        (await ShareFigures(subsidiary))
            .Should()
            .BeEquivalentTo([
                (BasicShares, 50_000_000m),
                (DilutedShares, 50_000m),
                (BasicEps, -2m),
            ]);

        var copy = ownCopy ? await SeedCopy(subsidiary) : (Guid?)null;
        await Extract(await SeedCopy(parent));
        if (copy is { } read)
            await Extract(read);

        foreach (
            var facts in new[]
            {
                ParentShareFigures(),
                ParentShareFigures(),
                new CompanyFactsResponse { Facts = [] },
            }
        )
        {
            await Import(subsidiary, facts);
            if (copy is { } again)
                await Extract(again);
            (await ShareFigures(subsidiary)).Should().BeEmpty();
            (await ShareRefusals(subsidiary)).Should().BeEmpty();
        }
    }

    // The subsidiary tags its own losses per share positive, and its diluted count in thousands. The basic loss is
    // stored negated, so a later read has to know the negated row for its own figure: taken for another company's, it
    // would be deleted and written anew every time. The diluted count another filing proves too small stays as filed.
    [Fact]
    public async Task SubsidiarysOwnNegatedLoss_OutlivesEveryRepeatedReadAndImport()
    {
        var (parent, subsidiary) = await SeedCompanies();
        await SeedQuarter(
            subsidiary,
            "0000201533-26-000021",
            (Profit, "USD", -100_000_000m),
            (BasicEps, "USD/shares", -2m),
            (DilutedEps, "USD/shares", -2m),
            (BasicShares, "shares", 50_000_000m),
            (DilutedShares, "shares", 50_000_000m)
        );
        var own =
            Own(Profit, "usd", -6, "100000000", "sign=\"-\"")
            + Own(BasicEps, "usdPerShare", 2, "2")
            + Own(DilutedEps, "usdPerShare", 2, "2")
            + Own(BasicShares, "shares", 0, "50000000")
            + Own(DilutedShares, "shares", 0, "50000");
        var copy = await SeedCopy(
            subsidiary,
            edit: envelope =>
                envelope
                    .Replace("</ix:resources>", OwnLossQuarter + "</ix:resources>")
                    .Replace("</body>", own + "</body>")
        );
        await SeedCopy(parent);

        await Extract(copy);

        await VerifyOwn();
        var snapshot = await Snapshot(subsidiary);
        var ledger = await ShareRefusalIds(subsidiary);

        await Extract(copy);
        await Import(subsidiary, ParentShareFigures(sharedOnly: true));
        await Import(subsidiary, new CompanyFactsResponse { Facts = [] });
        await Extract(copy);

        await VerifyOwn();
        (await Snapshot(subsidiary)).Should().Equal(snapshot);
        (await ShareRefusalIds(subsidiary)).Should().Equal(ledger);

        async Task VerifyOwn()
        {
            (await ShareFigures(subsidiary))
                .Should()
                .BeEquivalentTo([
                    (BasicShares, 50_000_000m),
                    (DilutedShares, 50_000m),
                    (BasicEps, -2m),
                ]);
            (await ShareRefusals(subsidiary))
                .Should()
                .BeEquivalentTo([
                    (BasicEps, 2m, nameof(FiledShareRule.CorrectedLossPerShare)),
                    (DilutedEps, 2m, nameof(FiledShareRule.UnprovenLossPerShare)),
                ]);
        }

        static string Own(string tag, string unit, int decimals, string value, string sign = "") =>
            $"<ix:nonFraction name=\"us-gaap:{tag}\" contextRef=\"own-loss\" unitRef=\"{unit}\" "
            + $"decimals=\"{decimals}\" {sign}>{value}</ix:nonFraction>";
    }

    private const string Profit = "NetIncomeLoss";
    private const string BasicEps = "EarningsPerShareBasic";
    private const string DilutedEps = "EarningsPerShareDiluted";
    private const string BasicShares = "WeightedAverageNumberOfSharesOutstandingBasic";
    private const string DilutedShares = "WeightedAverageNumberOfDilutedSharesOutstanding";

    // A quarter of the subsidiary's own that the recorded filing has no context for, written as it writes the others.
    private const string OwnLossQuarter =
        "<xbrli:context id=\"own-loss\"><xbrli:entity>"
        + "<xbrli:identifier scheme=\"http://www.sec.gov/CIK\">0000811156</xbrli:identifier>"
        + "<xbrli:segment><xbrldi:explicitMember dimension=\"dei:LegalEntityAxis\">"
        + "cms:ConsumersEnergyCompanyMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity>"
        + "<xbrli:period><xbrli:startDate>2026-04-01</xbrli:startDate>"
        + "<xbrli:endDate>2026-06-30</xbrli:endDate></xbrli:period></xbrli:context>";

    // A loss of 100 million over 50 million shares, the diluted ones counted in thousands in the shared filing alone.
    private static CompanyFactsResponse ParentShareFigures(bool sharedOnly = false)
    {
        const string before = "0000811156-26-000021";
        (string Tag, string Unit, decimal Shared, decimal Before)[] figures =
        [
            (Profit, "USD", -100_000_000m, -100_000_000m),
            (BasicEps, "USD/shares", 2m, -2m),
            (DilutedEps, "USD/shares", 0.6m, -2m),
            (BasicShares, "shares", 50_000_000m, 50_000_000m),
            (DilutedShares, "shares", 50_000m, 50_000_000m),
        ];
        return new CompanyFactsResponse
        {
            Facts = new()
            {
                ["us-gaap"] = figures.ToDictionary(
                    figure => figure.Tag,
                    figure => new CompanyFactConcept
                    {
                        Units = new()
                        {
                            [figure.Unit] =
                            [
                                .. sharedOnly ? [] : new[] { Value(before, 4, figure.Before) },
                                Value(Accession, 7, figure.Shared),
                            ],
                        },
                    }
                ),
            },
        };

        static CompanyFactValue Value(string accession, int month, decimal value)
        {
            var start = new DateOnly(2026, month, 1);
            return new CompanyFactValue
            {
                Start = start,
                End = start.AddMonths(3).AddDays(-1),
                Val = value,
                Accn = accession,
                Fy = 2026,
                Fp = month == 4 ? "Q2" : "Q3",
                Form = "10-Q",
                Filed = start.AddMonths(3).AddDays(26),
            };
        }
    }

    // The quarter to 30 June 2026 as a filing of the company's own stated it.
    private async Task SeedQuarter(
        Guid issuerId,
        string accession,
        params (string Tag, string Unit, decimal Value)[] figures
    )
    {
        await using var db = fixture.CreateDbContext();
        foreach (var (tag, unit, value) in figures)
        {
            var concept =
                await db.Set<FinancialConcept>()
                    .FirstOrDefaultAsync(row =>
                        row.Taxonomy == FactTaxonomy.UsGaap && row.Tag == tag
                    )
                ?? new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = tag };
            db.Add(
                new FinancialFact
                {
                    EquityIssuerId = issuerId,
                    FinancialConcept = concept,
                    Unit = unit,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new(2026, 4, 1),
                    PeriodEnd = new(2026, 6, 30),
                    Value = value,
                    FiscalYear = 2026,
                    FiscalPeriod = SecFiscalPeriod.Q2,
                    Form = DocumentType.TenQ,
                    FiledDate = new(2026, 7, 27),
                    AccessionNumber = accession,
                    Source = FinancialFactSource.FilingXbrl,
                }
            );
        }
        await db.SaveChangesAsync();
    }

    private async Task<List<(string Tag, decimal Value)>> ShareFigures(Guid issuerId)
    {
        string[] tags = [BasicEps, DilutedEps, BasicShares, DilutedShares];
        await using var db = fixture.CreateDbContext();
        return (
            await db.Set<FinancialFact>()
                .Where(fact =>
                    fact.EquityIssuerId == issuerId
                    && fact.AccessionNumber == Accession
                    && fact.DimensionsKey == ""
                    && tags.Contains(fact.FinancialConcept.Tag)
                )
                .Select(fact => new { fact.FinancialConcept.Tag, fact.Value })
                .ToListAsync()
        )
            .Select(fact => (fact.Tag, fact.Value))
            .ToList();
    }

    private async Task<List<(string Tag, decimal Filed, string Rule)>> ShareRefusals(Guid issuerId)
    {
        await using var db = fixture.CreateDbContext();
        return (
            await db.Set<FinancialFactRefusal>()
                .Where(row => row.EquityIssuerId == issuerId && row.AccessionNumber == Accession)
                .Select(row => new
                {
                    row.FinancialConcept.Tag,
                    row.Value,
                    row.Rule,
                })
                .ToListAsync()
        ).Select(row => (row.Tag, row.Value, row.Rule)).ToList();
    }

    private async Task<List<(Guid, DateTime)>> ShareRefusalIds(Guid issuerId)
    {
        await using var db = fixture.CreateDbContext();
        return (
            await db.Set<FinancialFactRefusal>()
                .Where(row => row.EquityIssuerId == issuerId)
                .OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.RefusedAt })
                .ToListAsync()
        )
            .Select(row => (row.Id, row.RefusedAt))
            .ToList();
    }

    private async Task<(long Shares, double Cap)> LineFigures(Guid issuerId)
    {
        await using var db = fixture.CreateDbContext();
        var line = await db.Set<EquitySecurity>()
            .Where(security => security.EquityIssuerId == issuerId)
            .Select(security => new { security.SharesOutstanding, security.MarketCapitalization })
            .SingleAsync();
        return (line.SharesOutstanding, line.MarketCapitalization);
    }

    private async Task SeedLaterStandaloneCover(Guid issuerId)
    {
        var document = new Document
        {
            EquityIssuerId = issuerId,
            Content = Stored("standalone-doc", [0x20]),
            DocumentType = DocumentType.TenK,
            ReportingDate = Filed.AddMonths(4),
            ReportingForDate = ReportDate.AddMonths(3),
            AccessionNumber = "0000201533-27-000001",
        };
        await using var db = fixture.CreateDbContext();
        db.Add(
            new IssuerCoverStatement
            {
                Document = document,
                EquityIssuerId = issuerId,
                Form = document.DocumentType,
                FiledDate = document.ReportingDate,
                AccessionNumber = document.AccessionNumber,
                RegistrantRole = FilingRegistrantRole.Filer,
            }
        );
        await db.SaveChangesAsync();
    }

    private async Task<FinancialFactRefusal> MoveFactToRefusalLedger(Guid issuerId)
    {
        await using var db = fixture.CreateDbContext();
        var fact = await db.Set<FinancialFact>().SingleAsync(row => row.EquityIssuerId == issuerId);
        var refusal = new FinancialFactRefusal
        {
            EquityIssuerId = issuerId,
            FinancialConceptId = fact.FinancialConceptId,
            AccessionNumber = fact.AccessionNumber,
            Source = fact.Source,
            Unit = fact.Unit,
            Value = fact.Value,
            PeriodStart = fact.PeriodStart,
            PeriodEnd = fact.PeriodEnd,
            PeriodType = fact.PeriodType,
            FiledDate = fact.FiledDate,
            Form = fact.Form,
            FiscalYear = fact.FiscalYear,
            FiscalPeriod = fact.FiscalPeriod,
            Rule = nameof(BalanceSheetRule.TotalBelowOwnLine),
            Evidence = "{}",
            RefusedAt = DateTime.UtcNow,
        };
        db.Add(refusal);
        db.Remove(fact);
        await db.SaveChangesAsync();
        return refusal;
    }

    private async Task<(Guid Parent, Guid Subsidiary)> SeedCompanies(
        ListedSecurityType subsidiaryTitle = ListedSecurityType.Unknown,
        bool subsidiaryActive = true
    )
    {
        EquityIssuer parent = TestSupport.EquityIssuerSeed.Create(
            Ticker: "CMS",
            Name: "CMS Energy",
            Cik: "811156",
            FiscalYearEndMonth: 12,
            FiscalYearEndDay: 31
        );
        EquityIssuer subsidiary = TestSupport.EquityIssuerSeed.Create(
            Ticker: "CMS-PB",
            Active: subsidiaryActive,
            Name: "Consumers Energy",
            Cik: "201533",
            FiscalYearEndMonth: 12,
            FiscalYearEndDay: 31,
            SharesOutStanding: ParentShares,
            MarketCapitalization: 1_000,
            ListedSecurityType: subsidiaryTitle
        );
        await using var db = fixture.CreateDbContext();
        db.AddRange(parent, subsidiary);
        await db.SaveChangesAsync();
        return (parent.Id, subsidiary.Id);
    }

    private async Task SetAttempts(Guid documentId, int version, int attempts, int attemptVersion)
    {
        await using var db = fixture.CreateDbContext();
        await db.Set<Document>()
            .Where(row => row.Id == documentId)
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(row => row.XbrlFactsVersion, version)
                    .SetProperty(row => row.XbrlFactsAttempts, attempts)
                    .SetProperty(row => row.XbrlFactsAttemptVersion, attemptVersion)
            );
    }

    // A copy read since the import holds the calendar that import stored. Without it the calendar alone makes it due.
    private async Task KeepCalendarOfLastRead(Guid issuerId)
    {
        await using var db = fixture.CreateDbContext();
        var calendar = await db.Set<FinancialFactsSyncStatus>()
            .Where(row => row.EquityIssuerId == issuerId)
            .Select(row => row.CalendarEvidenceFingerprint)
            .SingleAsync();
        calendar.Should().NotBeNull();
        await db.Set<Document>()
            .Where(row => row.EquityIssuerId == issuerId)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(row => row.XbrlCalendarEvidenceFingerprint, calendar)
            );
    }

    // A European report in euros that tags its earnings per share in dirhams, and the row an earlier read stored of it.
    private async Task<Guid> SeedEuropean(string lei, string storedUnit)
    {
        var envelope = System.Text.Encoding.UTF8.GetBytes(
            new EsefPerShareReport()
                .Money("Revenue", 2025, "6")
                .PerShare(EsefPerShareReport.BasicEps, 2025, "0,79")
                .Build(lei, "EUR", "AED")
        );
        var document = new Document
        {
            Issuer = new EquityIssuer
            {
                Name = lei,
                LegalEntityIdentifier = lei,
                FiscalYearEndMonth = 12,
                FiscalYearEndDay = 31,
            },
            Content = Stored("report", [0x20]),
            DocumentType = DocumentType.EsefAnnualReport,
            ReportingForDate = new(2025, 12, 31),
            ReportingDate = new(2026, 3, 31),
            AccessionNumber = $"{lei}-20251231-00",
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = Stored("xbrl-envelope", GzipCompressor.Compress(envelope)),
            XbrlUncompressedSize = envelope.Length,
        };
        await using var db = fixture.CreateDbContext();
        db.Add(document);
        if (storedUnit != null)
        {
            var concept =
                await db.Set<FinancialConcept>()
                    .FirstOrDefaultAsync(row => row.Tag == EsefPerShareReport.BasicEps)
                ?? new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.IfrsFull,
                    Tag = EsefPerShareReport.BasicEps,
                };
            db.Add(
                new FinancialFact
                {
                    EquityIssuerId = document.Issuer.Id,
                    FinancialConcept = concept,
                    Document = document,
                    Unit = storedUnit,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new(2025, 1, 1),
                    PeriodEnd = new(2025, 12, 31),
                    Value = 0.79m,
                    FiscalYear = 2025,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = document.DocumentType,
                    FiledDate = document.ReportingDate,
                    AccessionNumber = document.AccessionNumber,
                    DimensionsKey = "",
                }
            );
        }
        await db.SaveChangesAsync();
        return document.Id;
    }

    // The worker as it runs: a scope of its own a batch, and the extraction in scopes of its own.
    private async Task Sweep(List<Guid> reads, Func<Task> onOpen = null)
    {
        var files = Substitute.For<IFileManager>();
        files
            .GetContent(Arg.Any<File>())
            .Returns(async call =>
            {
                reads.Add(((File)call[0]).Id);
                if (onOpen != null)
                    await onOpen();
                return ((File)call[0]).FileContent.Bytes;
            });
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes
            .CreateScope()
            .Returns(_ =>
            {
                var db = fixture.CreateDbContext();
                _contexts.Add(db);
                var data = Scopes();
                return ServiceScopeSubstitute
                    .Create(
                        (typeof(EquiblesFinancialDbContext), db),
                        (typeof(DocumentRepository), new DocumentRepository(db)),
                        (
                            typeof(BalanceSheetRefusalGate),
                            new BalanceSheetRefusalGate(
                                data,
                                Substitute.For<ILogger<BalanceSheetRefusalGate>>()
                            )
                        ),
                        (
                            typeof(XbrlFactExtractionService),
                            new XbrlFactExtractionService(
                                data,
                                new InlineXbrlParser(),
                                new StandaloneXbrlParser(),
                                files,
                                Substitute.For<ILogger<XbrlFactExtractionService>>(),
                                trackingContext: db
                            )
                        )
                    )
                    .CreateScope();
            });
        await new SweepWorker(scopes).Run();
    }

    private sealed class SweepWorker(IServiceScopeFactory scopes)
        : XbrlFactsExtractionWorker(
            Substitute.For<ILogger<XbrlFactsExtractionWorker>>(),
            scopes,
            new ErrorReporter(scopes, Substitute.For<ILogger<ErrorReporter>>()),
            Options.Create(new XbrlFactsExtractionOptions { BatchSize = 2 })
        )
    {
        public Task Run() => DoWork(CancellationToken.None);
    }

    private async Task<Guid> SeedCopy(
        Guid issuerId,
        DateOnly? reportDate = null,
        string accession = Accession,
        XbrlCaptureStatus status = XbrlCaptureStatus.Captured,
        Func<string, string> edit = null
    )
    {
        var captured = status == XbrlCaptureStatus.Captured;
        var envelope = await System.IO.File.ReadAllBytesAsync(
            Path.Combine("TestAssets", "Sec", "CombinedCovers", "cms-10q-2026-09-30.htm.gz")
        );
        if (edit != null)
            envelope = GzipCompressor.Compress(
                Encoding.UTF8.GetBytes(
                    edit(Encoding.UTF8.GetString(GzipCompressor.Decompress(envelope)))
                )
            );
        var document = new Document
        {
            EquityIssuerId = issuerId,
            Content = Stored("primary-doc", [0x20]),
            DocumentType = DocumentType.TenQ,
            ReportingDate = Filed,
            ReportingForDate = reportDate ?? ReportDate,
            AccessionNumber = accession,
            XbrlStatus = status,
            XbrlType = captured ? XbrlType.InlineIxbrl : null,
            XbrlContent = captured ? Stored("xbrl-envelope", envelope) : null,
            XbrlFactsVersion = captured ? XbrlFactExtractionService.RegistrantReplayVersion - 1 : 0,
        };
        await using var db = fixture.CreateDbContext();
        db.Add(document);
        await db.SaveChangesAsync();
        return document.Id;
    }

    private static File Stored(string name, byte[] bytes) =>
        new()
        {
            Name = name,
            Extension = "gz",
            ContentType = "application/gzip",
            Size = bytes.Length,
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = bytes },
        };

    private async Task SeedFact(
        Guid issuerId,
        Guid? documentId,
        FinancialFactSource source,
        decimal value,
        FactTaxonomy taxonomy = FactTaxonomy.UsGaap,
        string tag = "Assets",
        string unit = "USD"
    )
    {
        await using var db = fixture.CreateDbContext();
        var concept = await db.Set<FinancialConcept>()
            .FirstOrDefaultAsync(row => row.Taxonomy == taxonomy && row.Tag == tag);
        if (concept == null)
            db.Add(concept = new FinancialConcept { Taxonomy = taxonomy, Tag = tag });
        db.Add(
            new FinancialFact
            {
                EquityIssuerId = issuerId,
                FinancialConcept = concept,
                DocumentId = documentId,
                Unit = unit,
                PeriodType = FactPeriodType.Instant,
                PeriodStart = ReportDate,
                PeriodEnd = ReportDate,
                Value = value,
                FiscalYear = 2026,
                FiscalPeriod = SecFiscalPeriod.Q3,
                Form = DocumentType.TenQ,
                FiledDate = Filed,
                AccessionNumber = Accession,
                Source = source,
            }
        );
        await db.SaveChangesAsync();
    }

    private static CompanyFactsResponse ParentFigures()
    {
        CompanyFactConcept Concept(string unit, decimal value) =>
            new()
            {
                Label = "Label",
                Units = new()
                {
                    [unit] =
                    [
                        new CompanyFactValue
                        {
                            End = ReportDate,
                            Val = value,
                            Accn = Accession,
                            Fy = 2026,
                            Fp = "Q3",
                            Form = "10-Q",
                            Filed = Filed,
                        },
                    ],
                },
            };
        return new CompanyFactsResponse
        {
            Facts = new()
            {
                ["us-gaap"] = new() { ["Assets"] = Concept("USD", ParentAssets) },
                ["dei"] = new()
                {
                    ["EntityCommonStockSharesOutstanding"] = Concept("shares", ParentShares),
                },
            },
        };
    }

    // The import reserves an hour before its next attempt only while one is unfinished, so every call here runs.
    private async Task Import(Guid issuerId, CompanyFactsResponse response)
    {
        var client = Substitute.For<ISecEdgarClient>();
        client.GetCompanyFacts(Arg.Any<string>()).Returns(response);
        await using var db = fixture.CreateDbContext();
        var issuer = await db.Set<EquityIssuer>().SingleAsync(row => row.Id == issuerId);
        await new FinancialFactsImportService(
            Scopes(),
            client,
            Substitute.For<ILogger<FinancialFactsImportService>>(),
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            )
        ).Import(issuer, CancellationToken.None);
    }

    private async Task Extract(Guid documentId)
    {
        await using var db = fixture.CreateDbContext();
        var document = await db.Set<Document>().SingleAsync(row => row.Id == documentId);
        var files = Substitute.For<IFileManager>();
        files.GetContent(Arg.Any<File>()).Returns(call => ((File)call[0]).FileContent.Bytes);
        await new XbrlFactExtractionService(
            Scopes(),
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            files,
            Substitute.For<ILogger<XbrlFactExtractionService>>()
        ).Extract(document, CancellationToken.None);
        document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        await db.SaveChangesAsync();
    }

    private async Task<List<(decimal, FinancialFactSource)>> Assets(Guid issuerId)
    {
        await using var db = fixture.CreateDbContext();
        return (
            await db.Set<FinancialFact>()
                .Where(fact =>
                    fact.EquityIssuerId == issuerId
                    && fact.DimensionsKey == ""
                    && fact.PeriodEnd == ReportDate
                    && fact.FinancialConcept.Tag == "Assets"
                )
                .Select(fact => new { fact.Value, fact.Source })
                .ToListAsync()
        )
            .Select(fact => (fact.Value, fact.Source))
            .ToList();
    }

    private async Task<List<(Guid, decimal, FinancialFactSource)>> Snapshot(Guid issuerId)
    {
        await using var db = fixture.CreateDbContext();
        return (
            await db.Set<FinancialFact>()
                .Where(fact => fact.EquityIssuerId == issuerId)
                .OrderBy(fact => fact.Id)
                .Select(fact => new
                {
                    fact.Id,
                    fact.Value,
                    fact.Source,
                })
                .ToListAsync()
        ).Select(fact => (fact.Id, fact.Value, fact.Source)).ToList();
    }

    private async Task<bool?> FilesAsCoRegistrant(Guid issuerId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Set<EquityIssuer>()
            .Where(row => row.Id == issuerId)
            .Select(row => row.FilesAsCoRegistrant)
            .SingleAsync();
    }

    private IServiceScopeFactory Scopes()
    {
        var factory = Substitute.For<IServiceScopeFactory>();
        factory
            .CreateScope()
            .Returns(_ =>
            {
                var db = fixture.CreateDbContext();
                _contexts.Add(db);
                var services = Substitute.For<IServiceProvider>();
                void Add<T>(T service) => services.GetService(typeof(T)).Returns(service);
                Add(db);
                Add(new FinancialConceptRepository(db));
                Add(new FinancialFactsSyncStatusRepository(db));
                Add(new DocumentRepository(db));
                Add(new EquityIssuerRepository(db));
                Add(new EquityIssuerTickerEvidenceRepository(db));
                Add(new IssuerSecurityRegistrationRepository(db));
                Add(new SecTickerDirectoryObservationRepository(db));
                Add(new IssuerCoverStatementRepository(db));
                Add<ISharesOutstandingProvider>(
                    new SharesOutstandingProvider(
                        new FinancialFactRepository(db),
                        new FinancialConceptRepository(db),
                        new StockSplitRepository(db),
                        equityIssuerRepository: new EquityIssuerRepository(db)
                    )
                );
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(services);
                return scope;
            });
        return factory;
    }
}
