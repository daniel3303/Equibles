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

    private async Task<(Document Document, FinancialConcept Capex)> Seed()
    {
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
            DocumentType = DocumentType.EsefAnnualReport,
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
                Form = DocumentType.EsefAnnualReport,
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
                XbrlFilingsClient.HeaderlessPause,
                TimeSpan.FromMinutes(XbrlFilingsClient.MaxThrottlePauseMinutes)
            ),
        };
        return new EsefTaxonomyAnchorService(
            new DocumentRepository(DbContext),
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new FinancialConceptAnchorRepository(DbContext),
            new EsefTaxonomyReadRepository(DbContext),
            client,
            TimeProvider.System,
            NullLogger<EsefTaxonomyAnchorService>()
        );
    }

    private static byte[] Package()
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
        }
        return output.ToArray();
    }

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
