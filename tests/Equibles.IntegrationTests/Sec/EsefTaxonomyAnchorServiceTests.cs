using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Integrations.XbrlFilings;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The anchor lane against Postgres: Legrand's FY2025 report, its capex line in its own concept, the filing index
/// that names the package, and the package's real taxonomy files served by byte range.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class EsefTaxonomyAnchorServiceTests : ParadeDbMcpTestBase
{
    public EsefTaxonomyAnchorServiceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private const string Lei = "969500XXRPGD7HCAFA90";
    private const string JsonUrl =
        "https://filings.xbrl.org/969500XXRPGD7HCAFA90/2025-12-31/ESEF/FR/0/Legrand-2025-12-31-1-FR.json";
    private const string PackagePath =
        "/969500XXRPGD7HCAFA90/2025-12-31/ESEF/FR/0/Legrand-2025-12-31-1-FR.zip";

    [Fact]
    public async Task Import_LegrandReport_StoresTheAnchorsAndLabelOfItsCapexLine()
    {
        var (document, capex) = await Seed();

        await Service().Import(CancellationToken.None);

        DbContext.ChangeTracker.Clear();
        var anchors = await DbContext
            .Set<FinancialConceptAnchor>()
            .Where(anchor =>
                anchor.DocumentId == document.Id && anchor.FinancialConceptId == capex.Id
            )
            .Select(anchor => new { anchor.IfrsConcept.Tag, anchor.IfrsIsWider })
            .ToListAsync();
        anchors
            .Select(anchor => (anchor.Tag, anchor.IfrsIsWider))
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    (
                        "PurchaseOfPropertyPlantAndEquipmentIntangibleAssetsOtherThanGoodwillInvestmentPropertyAndOtherNoncurrentAssets",
                        true
                    ),
                    ("PurchaseOfPropertyPlantAndEquipmentClassifiedAsInvestingActivities", false),
                    ("PurchaseOfIntangibleAssetsClassifiedAsInvestingActivities", false),
                }
            );
        (await DbContext.Set<FinancialConcept>().SingleAsync(concept => concept.Id == capex.Id))
            .Label.Should()
            .Be("Purchase of Intangible and Property Plant and Equipement");
        var read = await DbContext
            .Set<EsefTaxonomyRead>()
            .SingleAsync(row => row.DocumentId == document.Id);
        read.Version.Should().Be(EsefTaxonomyAnchorService.Version);
        read.Failure.Should().BeNull();
    }

    // The report's calculation linkbase states a filer line and an IFRS line under the investing total, and a line of
    // the filer's the report holds no fact for, which is skipped with the IFRS concept only it needed.
    [Fact]
    public async Task Import_CalculationArcs_AreStoredWithTheirConceptsResolved()
    {
        var (document, capex) = await Seed();
        var existing = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = "CashFlowsFromUsedInInvestingActivities",
        };
        DbContext.Add(existing);
        await DbContext.SaveChangesAsync();

        await Service().Import(CancellationToken.None);

        DbContext.ChangeTracker.Clear();
        var stored = await DbContext
            .Set<FinancialConceptCalculation>()
            .Where(calculation => calculation.DocumentId == document.Id)
            .Select(calculation => new
            {
                calculation.Role,
                Parent = calculation.ParentConcept.Tag,
                ParentId = calculation.ParentConceptId,
                Child = calculation.ChildConcept.Tag,
                calculation.ChildConceptId,
                calculation.Weight,
            })
            .ToListAsync();
        stored
            .Select(arc => (arc.Role, arc.Parent, arc.Child, arc.Weight))
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    (
                        "http://www.legrandgroup.com/role/CashFlows",
                        "CashFlowsFromUsedInInvestingActivities",
                        "legrand:AcquisitionActifsImmobilises",
                        -1m
                    ),
                    (
                        "http://www.legrandgroup.com/role/CashFlows",
                        "CashFlowsFromUsedInInvestingActivities",
                        "PurchaseOfIntangibleAssetsClassifiedAsInvestingActivities",
                        1m
                    ),
                }
            );
        stored.Should().OnlyContain(arc => arc.ParentId == existing.Id);
        stored.Should().Contain(arc => arc.ChildConceptId == capex.Id);
        (
            await DbContext
                .Set<FinancialConcept>()
                .CountAsync(concept => concept.Tag == "CashFlowsFromUsedInInvestingActivities")
        )
            .Should()
            .Be(1);
        (await DbContext.Set<FinancialConcept>().AnyAsync(concept => concept.Tag == "ProfitLoss"))
            .Should()
            .BeFalse();
        (await DbContext.Set<EsefTaxonomyRead>().SingleAsync(row => row.DocumentId == document.Id))
            .Version.Should()
            .Be(EsefTaxonomyAnchorService.Version);
    }

    // The readers name the report types to skip the documents that cannot hold arcs, so an arc under a type they do not
    // name would never be read.
    [Theory]
    [MemberData(nameof(ReportTypes))]
    public async Task Import_CalculationArcs_AreReadBackForItsCompanyWhateverTheReportType(
        string reportType
    )
    {
        var (document, _) = await Seed(DocumentType.FromValue(reportType));

        await Service().Import(CancellationToken.None);

        var arcs = new FinancialConceptCalculationRepository(DbContext).GetByIssuerIds([
            document.EquityIssuerId,
        ]);
        (await arcs.CountAsync()).Should().Be(2);
    }

    public static TheoryData<string> ReportTypes() =>
        new(DocumentType.Esef.Select(type => type.Value));

    // A report last read before the calculation arcs were stored is read again, and its rows are replaced, not added to.
    [Fact]
    public async Task Import_ReportReadAtVersionOne_IsReadAgainAndItsArcsReplaced()
    {
        var (document, _) = await Seed();
        var handler = new FilingsHost(Package());
        await Service(handler).Import(CancellationToken.None);
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<FinancialConceptCalculation>().ToListAsync()).ForEach(arc =>
            arc.Weight = 99m
        );
        (await DbContext.Set<EsefTaxonomyRead>().SingleAsync()).Version = 1;
        await DbContext.SaveChangesAsync();
        var requests = handler.Requests;

        await Service(handler).Import(CancellationToken.None);

        handler.Requests.Should().BeGreaterThan(requests);
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<FinancialConceptCalculation>().Select(arc => arc.Weight).ToListAsync())
            .Should()
            .BeEquivalentTo(new[] { -1m, 1m });
        (await DbContext.Set<EsefTaxonomyRead>().SingleAsync(row => row.DocumentId == document.Id))
            .Version.Should()
            .Be(EsefTaxonomyAnchorService.Version);
    }

    [Fact]
    public async Task Import_PackageWithAProfitOrLossPresentation_StoresItsOrderAndLabels()
    {
        var (_, capex) = await Seed();
        var profit = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "ProfitLoss" };
        DbContext.Add(profit);
        await DbContext.SaveChangesAsync();

        await Service(new FilingsHost(Package(PresentationLinkbase)))
            .Import(CancellationToken.None);

        DbContext.ChangeTracker.Clear();
        var read = await DbContext.Set<EsefTaxonomyRead>().SingleAsync();
        read.Version.Should().Be(EsefTaxonomyAnchorService.Version);
        var presentation = EsefIncomePresentation.Read(read.IncomePresentation);
        presentation.Rows.Select(row => row.ConceptId).Should().Equal(capex.Id, profit.Id);
        presentation.Rows[0].Label.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Import_VersionTwoReplay_RetainsExistingCalculationsAndAdvancesOnce()
    {
        await Seed();
        var handler = new FilingsHost(Package());
        await Service(handler).Import(CancellationToken.None);
        var ids = await DbContext
            .Set<FinancialConceptCalculation>()
            .Select(arc => arc.Id)
            .ToListAsync();
        (await DbContext.Set<EsefTaxonomyRead>().SingleAsync()).Version = 2;
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var initial = handler.Requests;

        await Service(handler).Import(CancellationToken.None);
        var replayed = handler.Requests;
        replayed.Should().BeGreaterThan(initial);
        await Service(handler).Import(CancellationToken.None);

        handler.Requests.Should().Be(replayed);
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<FinancialConceptCalculation>().Select(arc => arc.Id).ToListAsync())
            .Should()
            .BeEquivalentTo(ids);
        var read = await DbContext.Set<EsefTaxonomyRead>().SingleAsync();
        read.Version.Should().Be(EsefTaxonomyAnchorService.Version);
        read.IncomePresentation.Should().BeNull();
    }

    [Fact]
    public async Task Import_FailedPresentationReplay_KeepsPriorEvidenceAndBacksOff()
    {
        await Seed();
        await Service().Import(CancellationToken.None);
        var read = await DbContext.Set<EsefTaxonomyRead>().SingleAsync();
        read.Version = 2;
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var host = new FilingsHost(Package(), brokenIndex: true);

        await Service(host).Import(CancellationToken.None);
        var requests = host.Requests;
        await Service(host).Import(CancellationToken.None);

        host.Requests.Should().Be(requests);
        DbContext.ChangeTracker.Clear();
        read = await DbContext.Set<EsefTaxonomyRead>().SingleAsync();
        read.Version.Should().Be(2);
        read.Attempts.Should().Be(1);
        read.NextAttemptAt.Should().BeAfter(DateTime.UtcNow);
        (await DbContext.Set<FinancialConceptCalculation>().CountAsync()).Should().Be(2);
        (await DbContext.Set<FinancialConceptAnchor>().CountAsync()).Should().BePositive();
    }

    // A replay never holds back a new report, and takes a bounded share of a cycle.
    [Fact]
    public async Task Import_MoreReplaysThanACycleTakes_ReadsTheNewReportFirstAndLeavesTheRest()
    {
        var (added, capex) = await Seed();
        var replays = Enumerable
            .Range(0, EsefTaxonomyAnchorService.ReplayBatchSize + 1)
            .Select(index => new Document
            {
                EquityIssuerId = added.EquityIssuerId,
                ContentId = added.ContentId,
                DocumentType = added.DocumentType,
                // Newer than the new report, so only its priority puts that one in the cycle.
                ReportingDate = added.ReportingDate.AddDays(1),
                ReportingForDate = added.ReportingForDate,
                AccessionNumber = $"esef-replay-{index}",
                SourceUrl = $"https://filings.xbrl.org/{Lei}/{index}.json",
                XbrlType = added.XbrlType,
            })
            .ToList();
        foreach (var document in replays)
        {
            DbContext.Add(document);
            DbContext.Add(new EsefTaxonomyRead { Document = document, Version = 2 });
            DbContext.Add(
                new FinancialFact
                {
                    EquityIssuerId = added.EquityIssuerId,
                    FinancialConceptId = capex.Id,
                    Document = document,
                    Unit = "EUR",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new(2025, 1, 1),
                    PeriodEnd = new(2025, 12, 31),
                    FiscalYear = 2025,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Value = 1m,
                    Form = document.DocumentType,
                    FiledDate = document.ReportingDate,
                    AccessionNumber = document.AccessionNumber,
                    DimensionsKey = "",
                }
            );
        }
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await Service().Import(CancellationToken.None);

        DbContext.ChangeTracker.Clear();
        var reads = await DbContext.Set<EsefTaxonomyRead>().ToListAsync();
        reads
            .Single(read => read.DocumentId == added.Id)
            .Version.Should()
            .Be(EsefTaxonomyAnchorService.Version);
        // The index lists no package for the replayed addresses, so each one tried is charged.
        reads
            .Count(read => read.Attempts == 1)
            .Should()
            .Be(EsefTaxonomyAnchorService.ReplayBatchSize);
        reads.Count(read => read is { Version: 2, Attempts: 0 }).Should().Be(1);
    }

    // A read report is not read again at the same version, so a cycle makes no further requests.
    [Fact]
    public async Task Import_ReportAlreadyRead_IsNotReadAgain()
    {
        await Seed();
        var handler = new FilingsHost(Package());
        await Service(handler).Import(CancellationToken.None);
        var requests = handler.Requests;

        await Service(handler).Import(CancellationToken.None);

        handler.Requests.Should().Be(requests);
    }

    // An index that answers with something other than its JSON is that report's failed try, recorded and backed off,
    // so the report does not stay first in every later batch.
    [Fact]
    public async Task Import_IndexAnswersHtml_RecordsAFailedTry()
    {
        var (document, _) = await Seed();

        await Service(new FilingsHost(Package(), brokenIndex: true)).Import(CancellationToken.None);

        DbContext.ChangeTracker.Clear();
        var read = await DbContext
            .Set<EsefTaxonomyRead>()
            .SingleAsync(row => row.DocumentId == document.Id);
        read.Version.Should().Be(0);
        read.Attempts.Should().Be(1);
        read.NextAttemptAt.Should().BeAfter(DateTime.UtcNow.AddDays(3));
        (await DbContext.Set<FinancialConceptAnchor>().CountAsync()).Should().Be(0);
    }

    // A host refusing requests says nothing about the report, so the try is not charged and the report is read on
    // a later cycle rather than rested for days.
    [Fact]
    public async Task Import_HostRefusing_LeavesTheReportUncharged()
    {
        var (document, _) = await Seed();
        var host = new FilingsHost(Package(), refusing: true);

        await Service(host).Import(CancellationToken.None);

        host.Requests.Should().Be(1, "the refusal closed the host for longer than the read waits");
        DbContext.ChangeTracker.Clear();
        (
            await DbContext
                .Set<EsefTaxonomyRead>()
                .AnyAsync(row =>
                    row.DocumentId == document.Id && (row.Attempts > 0 || row.NextAttemptAt != null)
                )
        )
            .Should()
            .BeFalse();
    }

    private async Task<(Document Document, FinancialConcept Capex)> Seed(
        DocumentType reportType = null
    )
    {
        reportType ??= DocumentType.EsefAnnualReport;
        var issuer = new EquityIssuer { Name = "Legrand", LegalEntityIdentifier = Lei };
        var document = new Document
        {
            Issuer = issuer,
            Content = new File
            {
                Name = "primary-doc",
                Extension = "txt",
                ContentType = "text/plain",
                Size = 1,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
            },
            DocumentType = reportType,
            ReportingDate = new DateOnly(2026, 4, 9),
            ReportingForDate = new DateOnly(2025, 12, 31),
            AccessionNumber = "esef-legrand-2025-fr",
            SourceUrl = JsonUrl,
            XbrlType = XbrlType.JsonXbrl,
        };
        var capex = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Custom,
            Tag = "legrand:AcquisitionActifsImmobilises",
        };
        DbContext.Add(
            new FinancialFact
            {
                Issuer = issuer,
                FinancialConcept = capex,
                Document = document,
                Unit = "EUR",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new(2025, 1, 1),
                PeriodEnd = new(2025, 12, 31),
                FiscalYear = 2025,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Value = 221100000m,
                Form = reportType,
                FiledDate = document.ReportingDate,
                AccessionNumber = document.AccessionNumber,
                DimensionsKey = "",
            }
        );
        await DbContext.SaveChangesAsync();
        return (document, capex);
    }

    private EsefTaxonomyAnchorService Service(FilingsHost host = null)
    {
        // A gate of its own, so a refusal one test scripts never closes the host to another.
        var client = new XbrlFilingsClient(new HttpClient(host ?? new FilingsHost(Package())))
        {
            Pace = new NoPace(),
            Gate = new Equibles.Integrations.Common.RateLimiter.ThrottleGate(
                TimeProvider.System,
                XbrlFilingsClient.RefusalPause,
                TimeSpan.FromMinutes(XbrlFilingsClient.MaxThrottlePauseMinutes)
            ),
        };
        return new EsefTaxonomyAnchorService(
            new DocumentRepository(DbContext),
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new FinancialConceptAnchorRepository(DbContext),
            new FinancialConceptCalculationRepository(DbContext),
            new EsefTaxonomyReadRepository(DbContext),
            client,
            TimeProvider.System,
            NullLogger<EsefTaxonomyAnchorService>()
        );
    }

    private static byte[] Package(string presentationLinkbase = null)
    {
        var root = Path.Combine(
            AppContext.BaseDirectory,
            "TestAssets",
            "Esef",
            "legrand-2025-taxonomy"
        );
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (
                var report = zip.CreateEntry(
                        "Legrand-2025-12-31-1-FR/reports/Legrand-2025-12-31-1-FR.xhtml",
                        CompressionLevel.NoCompression
                    )
                    .Open()
            )
                report.Write(new byte[200_000]);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                using var entry = zip.CreateEntry(
                        Path.GetRelativePath(root, file).Replace('\\', '/')
                    )
                    .Open();
                entry.Write(System.IO.File.ReadAllBytes(file));
            }
            using var calculation = zip.CreateEntry(
                    "Legrand-2025-12-31-1-FR/www.legrandgroup.com/Legrand-2025-12-31_cal.xml"
                )
                .Open();
            calculation.Write(Encoding.UTF8.GetBytes(CalculationLinkbase));
            calculation.Dispose();
            if (presentationLinkbase != null)
            {
                using var presentation = zip.CreateEntry(
                        "Legrand-2025-12-31-1-FR/www.legrandgroup.com/Legrand-income_pre.xml"
                    )
                    .Open();
                presentation.Write(Encoding.UTF8.GetBytes(presentationLinkbase));
            }
        }
        return output.ToArray();
    }

    private const string CalculationLinkbase = """
        <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
          <link:calculationLink xlink:type="extended" xlink:role="http://www.legrandgroup.com/role/CashFlows">
            <link:loc xlink:type="locator" xlink:label="investing" xlink:href="https://xbrl.ifrs.org/taxonomy/2024-03-27/full_ifrs/full_ifrs-cor_2024-03-27.xsd#ifrs-full_CashFlowsFromUsedInInvestingActivities"/>
            <link:loc xlink:type="locator" xlink:label="intangibles" xlink:href="https://xbrl.ifrs.org/taxonomy/2024-03-27/full_ifrs/full_ifrs-cor_2024-03-27.xsd#ifrs-full_PurchaseOfIntangibleAssetsClassifiedAsInvestingActivities"/>
            <link:loc xlink:type="locator" xlink:label="capex" xlink:href="Legrand-2025-12-31.xsd#Legrand_AcquisitionActifsImmobilises"/>
            <link:loc xlink:type="locator" xlink:label="reserves" xlink:href="Legrand-2025-12-31.xsd#Legrand_Reserves"/>
            <link:loc xlink:type="locator" xlink:label="profit" xlink:href="https://xbrl.ifrs.org/taxonomy/2024-03-27/full_ifrs/full_ifrs-cor_2024-03-27.xsd#ifrs-full_ProfitLoss"/>
            <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="investing" xlink:to="capex" weight="-1"/>
            <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="investing" xlink:to="intangibles" weight="1"/>
            <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="profit" xlink:to="reserves" weight="1"/>
          </link:calculationLink>
        </link:linkbase>
        """;

    private const string PresentationLinkbase = """
        <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
          <link:presentationLink xlink:type="extended" xlink:role="http://www.legrandgroup.com/role/Income">
            <link:loc xlink:type="locator" xlink:label="root" xlink:href="https://xbrl.ifrs.org/taxonomy/2024-03-27/full_ifrs/full_ifrs-cor_2024-03-27.xsd#ifrs-full_IncomeStatementAbstract"/>
            <link:loc xlink:type="locator" xlink:label="section" xlink:href="https://xbrl.ifrs.org/taxonomy/2024-03-27/full_ifrs/full_ifrs-cor_2024-03-27.xsd#ifrs-full_ProfitLossAbstract"/>
            <link:loc xlink:type="locator" xlink:label="profit" xlink:href="https://xbrl.ifrs.org/taxonomy/2024-03-27/full_ifrs/full_ifrs-cor_2024-03-27.xsd#ifrs-full_ProfitLoss"/>
            <link:loc xlink:type="locator" xlink:label="capex" xlink:href="Legrand-2025-12-31.xsd#Legrand_AcquisitionActifsImmobilises"/>
            <link:presentationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="root" xlink:to="section" order="1"/>
            <link:presentationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="section" xlink:to="capex" order="1"/>
            <link:presentationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="section" xlink:to="profit" order="2"/>
          </link:presentationLink>
        </link:linkbase>
        """;

    private sealed class NoPace : Equibles.Integrations.Common.RateLimiter.IRateLimiter
    {
        public Task WaitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void PauseFor(TimeSpan duration) { }

        public bool IsThrottled => false;
    }

    // The filing index answers with the report's filing, and the package answers byte ranges.
    private sealed class FilingsHost(
        byte[] package,
        bool brokenIndex = false,
        bool refusing = false
    ) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests++;
            if (refusing)
            {
                var refused = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    RequestMessage = request,
                };
                refused.Headers.RetryAfter = new RetryConditionHeaderValue(
                    TimeSpan.FromMinutes(10)
                );
                return Task.FromResult(refused);
            }
            if (brokenIndex && request.RequestUri!.AbsolutePath == "/api/filings")
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = request,
                        Content = new StringContent(
                            "<html>maintenance</html>",
                            Encoding.UTF8,
                            "text/html"
                        ),
                    }
                );
            if (request.RequestUri!.AbsolutePath == "/api/filings")
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = request,
                        Content = new StringContent(
                            Index,
                            Encoding.UTF8,
                            "application/vnd.api+json"
                        ),
                    }
                );
            if (request.RequestUri.AbsolutePath != PackagePath)
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request }
                );
            var range = request.Headers.Range!.Ranges.Single();
            var from = range.From ?? Math.Max(0, package.Length - range.To!.Value);
            var to =
                range.From == null
                    ? package.Length - 1
                    : Math.Min(range.To!.Value, package.Length - 1);
            var content = new ByteArrayContent(
                package.AsSpan((int)from, (int)(to - from + 1)).ToArray()
            );
            content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, package.Length);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    RequestMessage = request,
                    Content = content,
                }
            );
        }

        private const string Index = """
            {"data": [{"type": "filing", "id": "1", "attributes": {"period_end": "2025-12-31", "country": "FR",
              "package_url": "/969500XXRPGD7HCAFA90/2025-12-31/ESEF/FR/0/Legrand-2025-12-31-1-FR.zip",
              "json_url": "/969500XXRPGD7HCAFA90/2025-12-31/ESEF/FR/0/Legrand-2025-12-31-1-FR.json",
              "report_url": "/969500XXRPGD7HCAFA90/2025-12-31/ESEF/FR/0/Legrand-2025-12-31-1-FR/reports/Legrand-2025-12-31-1-FR.xhtml",
              "error_count": 0, "fxo_id": "969500XXRPGD7HCAFA90-2025-12-31-ESEF-FR-0"},
              "relationships": {"entity": {"data": {"type": "entity", "id": "9"}}}}],
             "included": [{"type": "entity", "id": "9", "attributes": {"identifier": "969500XXRPGD7HCAFA90", "name": "Legrand"}}],
             "meta": {"count": 1}}
            """;
    }
}
