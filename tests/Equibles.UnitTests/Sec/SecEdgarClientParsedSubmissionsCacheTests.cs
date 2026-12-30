using System.Net;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

public class SecEdgarClientParsedSubmissionsCacheTests
{
    private const string UnpaddedCik = "320193";
    private const string PaddedCik = "0000320193";
    private const string MainPath = "/submissions/CIK0000320193.json";
    private const string Archive1Path = "/submissions/CIK0000320193-submissions-001.json";
    private const string Archive2Path = "/submissions/CIK0000320193-submissions-002.json";

    [Fact]
    public async Task GetCompanyFilings_RepeatedCallsWithDifferentFiltersAndCikSpellings_ParsesOnceAndPreservesCallerCikSpelling()
    {
        var bodies = BuildMultiArchiveFixtures();
        var handler = new PerPathHandler(bodies);
        var sut = BuildClient(handler);

        var unpaddedTenKs = await sut.GetCompanyFilings(UnpaddedCik, edgarForm: "10-K");
        var paddedTenQs = await sut.GetCompanyFilings(
            PaddedCik,
            edgarForm: "10-Q",
            fromDate: new DateOnly(2022, 1, 1),
            toDate: new DateOnly(2024, 12, 31)
        );
        var partialPaddedEightKs = await sut.GetCompanyFilings("00320193", edgarForm: "8-K");
        var unpaddedAll = await sut.GetCompanyFilings(UnpaddedCik);
        var paddedAll = await sut.GetCompanyFilings(PaddedCik);
        var latestTenKReport = await sut.GetMostRecentReportDate(UnpaddedCik, "10-K");

        unpaddedTenKs.Should().OnlyContain(f => f.Cik == UnpaddedCik && f.Form == "10-K");
        unpaddedTenKs
            .Select(f => f.AccessionNumber)
            .Should()
            .Equal("0000320193-24-000001", "0000320193-22-000001", "0000320193-20-000001");
        unpaddedTenKs[0]
            .DocumentUrl.Should()
            .Be("https://www.sec.gov/Archives/edgar/data/0000320193/0000320193-24-000001.txt");

        paddedTenQs.Should().OnlyContain(f => f.Cik == PaddedCik && f.Form == "10-Q");
        paddedTenQs.Select(f => f.AccessionNumber).Should().Equal("0000320193-23-000002");

        partialPaddedEightKs.Should().ContainSingle();
        partialPaddedEightKs[0].Cik.Should().Be("00320193");
        partialPaddedEightKs[0].Items.Should().Be("2.02,9.01");
        partialPaddedEightKs[0].FileNumber.Should().Be("001-36743");

        paddedAll
            .Should()
            .BeEquivalentTo(
                unpaddedAll,
                options => options.WithStrictOrdering().Excluding(f => f.Cik)
            );
        paddedAll.Should().OnlyContain(f => f.Cik == PaddedCik);
        unpaddedAll.Should().OnlyContain(f => f.Cik == UnpaddedCik);

        latestTenKReport.Should().Be(new DateOnly(2024, 9, 28));

        handler.CallCountFor(MainPath).Should().Be(1);
        handler.CallCountFor(Archive1Path).Should().Be(1);
        handler.CallCountFor(Archive2Path).Should().Be(1);
        sut.MainSubmissionsParseCount.Should().Be(1);
        sut.ArchiveSubmissionsParseCount.Should().Be(2);
    }

    [Fact]
    public async Task GetCompanyFilings_MutatingReturnedListAndFilingData_DoesNotCorruptSubsequentCalls()
    {
        var handler = new PerPathHandler(BuildMultiArchiveFixtures());
        var sut = BuildClient(handler);

        var first = await sut.GetCompanyFilings(UnpaddedCik);
        var originalFirst = first[0];
        var originalCount = first.Count;
        var originalAccession = originalFirst.AccessionNumber;
        var originalForm = originalFirst.Form;
        var originalFilingDate = originalFirst.FilingDate;
        var originalReportDate = originalFirst.ReportDate;
        var originalDocument = originalFirst.PrimaryDocument;
        var originalDescription = originalFirst.Description;
        var originalUrl = originalFirst.DocumentUrl;
        var originalItems = originalFirst.Items;
        var originalFileNumber = originalFirst.FileNumber;

        originalFirst.Cik = "9999999999";
        originalFirst.AccessionNumber = "MUTATED";
        originalFirst.Form = "MUTATED";
        originalFirst.FilingDate = new DateOnly(1999, 1, 1);
        originalFirst.ReportDate = new DateOnly(1999, 1, 1);
        originalFirst.PrimaryDocument = "mutated.htm";
        originalFirst.Description = "mutated";
        originalFirst.DocumentUrl = "https://invalid.example/mutated.txt";
        originalFirst.Items = "9.99";
        originalFirst.FileNumber = "999-99999";
        first.Clear();

        var second = await sut.GetCompanyFilings(UnpaddedCik);

        second.Should().NotBeSameAs(first);
        second.Should().HaveCount(originalCount);
        second[0].Should().NotBeSameAs(originalFirst);
        second[0].Cik.Should().Be(UnpaddedCik);
        second[0].AccessionNumber.Should().Be(originalAccession);
        second[0].Form.Should().Be(originalForm);
        second[0].FilingDate.Should().Be(originalFilingDate);
        second[0].ReportDate.Should().Be(originalReportDate);
        second[0].PrimaryDocument.Should().Be(originalDocument);
        second[0].Description.Should().Be(originalDescription);
        second[0].DocumentUrl.Should().Be(originalUrl);
        second[0].Items.Should().Be(originalItems);
        second[0].FileNumber.Should().Be(originalFileNumber);

        sut.MainSubmissionsParseCount.Should().Be(1);
        sut.ArchiveSubmissionsParseCount.Should().Be(2);
    }

    [Fact]
    public async Task GetCompanyFilings_RaggedRowInRecentWithValidDuplicateInArchive_RejectsRaggedBeforeDeduplication()
    {
        // Row 1 in recent has an accession number but Form is ragged (only 1 entry), so row 1 must
        // be rejected before accession deduplication — allowing the valid archive copy to survive.
        const string mainJson = """
            {
              "cik": "320193",
              "name": "Apple Inc.",
              "filings": {
                "recent": {
                  "accessionNumber": ["0000320193-24-000001", "0000320193-23-000099"],
                  "filingDate":      ["2024-11-01",            "2023-11-01"],
                  "reportDate":      ["2024-09-28",            "2023-09-30"],
                  "form":            ["10-K"],
                  "primaryDocument": ["aapl-20240928.htm",     "aapl-20230930.htm"],
                  "primaryDocDescription": ["10-K"]
                },
                "files": [
                  {
                    "name": "CIK0000320193-submissions-001.json",
                    "filingCount": 1,
                    "filingFrom": "2023-01-01",
                    "filingTo": "2023-12-31"
                  }
                ]
              }
            }
            """;
        const string archiveJson = """
            {
              "accessionNumber": ["0000320193-23-000099"],
              "filingDate":      ["2023-11-03"],
              "reportDate":      ["2023-09-30"],
              "form":            ["10-K"],
              "primaryDocument": ["archive-20230930.htm"],
              "primaryDocDescription": ["Archive 10-K"]
            }
            """;

        var handler = new PerPathHandler(
            new() { [MainPath] = mainJson, [Archive1Path] = archiveJson }
        );
        var sut = BuildClient(handler);

        var cold = await sut.GetCompanyFilings(UnpaddedCik, edgarForm: "10-K");
        var warm = await sut.GetCompanyFilings(PaddedCik, edgarForm: "10-K");

        cold.Select(f => f.AccessionNumber)
            .Should()
            .Equal("0000320193-24-000001", "0000320193-23-000099");
        cold[1].PrimaryDocument.Should().Be("archive-20230930.htm");
        warm.Select(f => f.AccessionNumber)
            .Should()
            .Equal("0000320193-24-000001", "0000320193-23-000099");
        warm[1].Cik.Should().Be(PaddedCik);
        sut.MainSubmissionsParseCount.Should().Be(1);
        sut.ArchiveSubmissionsParseCount.Should().Be(1);
    }

    [Fact]
    public async Task GetCompanyFilings_DuplicateAccessionWithDifferentFormOrDate_DeduplicatesRecentFirstBeforeFiltering()
    {
        // ACC-OVERLAP appears in recent as 10-K/A (2024-05-10) and in archive as 10-K (2024-02-01).
        // ACC-DUP appears twice in recent: first as 8-K/A (2024-06-01), second as 8-K (2024-03-01).
        // Deduplicating recent-first BEFORE filtering ensures neither stale copy leaks through.
        const string mainJson = """
            {
              "cik": "320193",
              "name": "Apple Inc.",
              "filings": {
                "recent": {
                  "accessionNumber": ["ACC-OVERLAP",      "ACC-DUP",          "ACC-DUP"],
                  "filingDate":      ["2024-05-10",       "2024-06-01",       "2024-03-01"],
                  "reportDate":      ["2023-12-31",       "2024-05-31",       "2024-02-28"],
                  "form":            ["10-K/A",           "8-K/A",            "8-K"],
                  "primaryDocument": ["recent-10ka.htm",  "recent-8ka.htm",   "stale-8k.htm"],
                  "primaryDocDescription": ["Amended 10-K", "Amended 8-K",    "Stale 8-K"]
                },
                "files": [
                  {
                    "name": "CIK0000320193-submissions-001.json",
                    "filingCount": 1,
                    "filingFrom": "2024-01-01",
                    "filingTo": "2024-06-30"
                  }
                ]
              }
            }
            """;
        const string archiveJson = """
            {
              "accessionNumber": ["ACC-OVERLAP"],
              "filingDate":      ["2024-02-01"],
              "reportDate":      ["2023-12-31"],
              "form":            ["10-K"],
              "primaryDocument": ["archive-10k.htm"],
              "primaryDocDescription": ["Archive 10-K"]
            }
            """;

        var handler = new PerPathHandler(
            new() { [MainPath] = mainJson, [Archive1Path] = archiveJson }
        );
        var sut = BuildClient(handler);

        var tenKs = await sut.GetCompanyFilings(UnpaddedCik, edgarForm: "10-K");
        var eightKs = await sut.GetCompanyFilings(UnpaddedCik, edgarForm: "8-K");
        var earlyWindow = await sut.GetCompanyFilings(
            UnpaddedCik,
            toDate: new DateOnly(2024, 3, 15)
        );
        var tenKAmendments = await sut.GetCompanyFilings(PaddedCik, edgarForm: "10-K/A");
        var eightKAmendments = await sut.GetCompanyFilings(PaddedCik, edgarForm: "8-K/A");

        tenKs.Should().BeEmpty();
        eightKs.Should().BeEmpty();
        earlyWindow.Should().BeEmpty();

        tenKAmendments.Should().ContainSingle();
        tenKAmendments[0].AccessionNumber.Should().Be("ACC-OVERLAP");
        tenKAmendments[0].FilingDate.Should().Be(new DateOnly(2024, 5, 10));
        tenKAmendments[0].PrimaryDocument.Should().Be("recent-10ka.htm");

        eightKAmendments.Should().ContainSingle();
        eightKAmendments[0].AccessionNumber.Should().Be("ACC-DUP");
        eightKAmendments[0].FilingDate.Should().Be(new DateOnly(2024, 6, 1));
        eightKAmendments[0].PrimaryDocument.Should().Be("recent-8ka.htm");

        sut.MainSubmissionsParseCount.Should().Be(1);
        sut.ArchiveSubmissionsParseCount.Should().Be(1);
    }

    [Fact]
    public async Task GetCompanyFilings_CachedParseVsFreshClientAcrossFiltersAndArchives_ProducesIdenticalResults()
    {
        var bodies = BuildMultiArchiveFixtures();
        var warmHandler = new PerPathHandler(bodies);
        var warmClient = BuildClient(warmHandler);

        // Prime via GetCompanyMetadata (the production DocumentScraper pattern).
        var metadata = await warmClient.GetCompanyMetadata(UnpaddedCik);
        metadata.Should().NotBeNull();
        metadata.HasArchivedFilings.Should().BeTrue();

        var queries = new (string Cik, string Form, DateOnly? From, DateOnly? To)[]
        {
            (UnpaddedCik, null, null, null),
            (PaddedCik, null, null, null),
            (UnpaddedCik, "10-K", null, null),
            (PaddedCik, "8-K", new DateOnly(2023, 1, 1), new DateOnly(2024, 12, 31)),
            (UnpaddedCik, "10-Q", new DateOnly(2021, 1, 1), new DateOnly(2023, 12, 31)),
            (PaddedCik, "4", new DateOnly(2024, 1, 1), null),
            (UnpaddedCik, null, null, new DateOnly(2021, 6, 30)),
            (PaddedCik, "DEF 14A", null, null),
        };

        foreach (var (cik, form, fromDate, toDate) in queries)
        {
            var freshClient = BuildClient(new PerPathHandler(bodies));

            var cachedResult = await warmClient.GetCompanyFilings(cik, form, fromDate, toDate);
            var freshResult = await freshClient.GetCompanyFilings(cik, form, fromDate, toDate);

            cachedResult
                .Should()
                .BeEquivalentTo(freshResult, options => options.WithStrictOrdering());
        }

        warmHandler.CallCountFor(MainPath).Should().Be(1);
        warmHandler.CallCountFor(Archive1Path).Should().Be(1);
        warmHandler.CallCountFor(Archive2Path).Should().Be(1);
        warmClient.MainSubmissionsParseCount.Should().Be(1);
        warmClient.ArchiveSubmissionsParseCount.Should().Be(2);
    }

    [Fact]
    public async Task GetCompanyMetadata_CalledTwiceForSameCik_FetchesFreshAndRefreshesCachedParsedFilings()
    {
        const string firstPayload = """
            {
              "cik": "320193",
              "name": "Apple Old",
              "filings": {
                "recent": {
                  "accessionNumber": ["0000320193-24-000001"],
                  "filingDate":      ["2024-11-01"],
                  "reportDate":      ["2024-09-28"],
                  "form":            ["10-K"],
                  "primaryDocument": ["old.htm"],
                  "primaryDocDescription": ["Old 10-K"]
                },
                "files": []
              }
            }
            """;
        const string secondPayload = """
            {
              "cik": "320193",
              "name": "Apple New",
              "filings": {
                "recent": {
                  "accessionNumber": ["0000320193-25-000001", "0000320193-24-000001"],
                  "filingDate":      ["2025-11-01",            "2024-11-01"],
                  "reportDate":      ["2025-09-27",            "2024-09-28"],
                  "form":            ["10-K",                  "10-K"],
                  "primaryDocument": ["new.htm",               "old.htm"],
                  "primaryDocDescription": ["New 10-K",        "Old 10-K"]
                },
                "files": []
              }
            }
            """;

        var responses = new Queue<string>([firstPayload, secondPayload]);
        var handler = new SequenceHandler(responses);
        var sut = BuildClient(handler);

        var firstMeta = await sut.GetCompanyMetadata(UnpaddedCik);
        var firstFilings = await sut.GetCompanyFilings(UnpaddedCik);
        var secondMeta = await sut.GetCompanyMetadata(UnpaddedCik);
        var secondFilings = await sut.GetCompanyFilings(UnpaddedCik);

        firstMeta.Name.Should().Be("Apple Old");
        firstFilings.Select(f => f.AccessionNumber).Should().Equal("0000320193-24-000001");
        secondMeta.Name.Should().Be("Apple New");
        secondFilings
            .Select(f => f.AccessionNumber)
            .Should()
            .Equal("0000320193-25-000001", "0000320193-24-000001");
        handler.CallCount.Should().Be(2);
        sut.MainSubmissionsParseCount.Should().Be(2);
    }

    [Fact]
    public async Task GetSubmissionsIndex_AfterGetCompanyFilingsCachedPayload_RetainsStrictRawJsonValidation()
    {
        const string missingAccessionJson = """
            {
              "cik": "320193",
              "filings": {
                "recent": { "filingDate": ["2024-01-10"] },
                "files": []
              }
            }
            """;

        var handler = new PerPathHandler(new() { [MainPath] = missingAccessionJson });
        var sut = BuildClient(handler);

        var filings = await sut.GetCompanyFilings(UnpaddedCik);
        filings.Should().BeEmpty();

        ISecEdgarSubmissionsClient strictClient = sut;
        var act = () => strictClient.GetSubmissionsIndex(UnpaddedCik);

        await act.Should().ThrowAsync<InvalidDataException>();
        handler.CallCountFor(MainPath).Should().Be(1);
    }

    [Fact]
    public async Task GetCompanyFilings_CikSwitch_EvictsPreviousParsedCacheAndReparsesOnReturn()
    {
        const string otherCik = "789019";
        const string otherPath = "/submissions/CIK0000789019.json";
        const string otherJson = """
            {
              "cik": "789019",
              "filings": {
                "recent": {
                  "accessionNumber": ["0000789019-24-000001"],
                  "filingDate":      ["2024-07-30"],
                  "reportDate":      ["2024-06-30"],
                  "form":            ["10-K"],
                  "primaryDocument": ["msft.htm"],
                  "primaryDocDescription": ["10-K"]
                },
                "files": []
              }
            }
            """;

        var bodies = BuildMultiArchiveFixtures();
        bodies[otherPath] = otherJson;
        var handler = new PerPathHandler(bodies);
        var sut = BuildClient(handler);

        await sut.GetCompanyFilings(UnpaddedCik, fromDate: new DateOnly(2024, 1, 1));
        await sut.GetCompanyFilings(PaddedCik, fromDate: new DateOnly(2024, 1, 1));
        sut.MainSubmissionsParseCount.Should().Be(1);

        var other = await sut.GetCompanyFilings(otherCik);
        other.Should().ContainSingle().Which.AccessionNumber.Should().Be("0000789019-24-000001");
        sut.MainSubmissionsParseCount.Should().Be(2);

        await sut.GetCompanyFilings(UnpaddedCik, fromDate: new DateOnly(2024, 1, 1));
        sut.MainSubmissionsParseCount.Should().Be(3);
        handler.CallCountFor(MainPath).Should().Be(2);
    }

    private static Dictionary<string, string> BuildMultiArchiveFixtures()
    {
        const string mainJson = """
            {
              "cik": "320193",
              "name": "Apple Inc.",
              "entityType": "operating",
              "fiscalYearEnd": "0928",
              "filings": {
                "recent": {
                  "accessionNumber": [
                    "0000320193-24-000001",
                    "0000320193-24-000002",
                    "0000320193-23-000002",
                    "0000320193-23-000003"
                  ],
                  "filingDate": [
                    "2024-11-01",
                    "2024-08-01",
                    "2023-08-04",
                    "2023-05-05"
                  ],
                  "reportDate": [
                    "2024-09-28",
                    "2024-08-01",
                    "2023-07-01",
                    ""
                  ],
                  "form": [
                    "10-K",
                    "8-K",
                    "10-Q"
                  ],
                  "primaryDocument": [
                    "aapl-20240928.htm",
                    "aapl-20240801.htm",
                    "aapl-20230701.htm",
                    "aapl-ragged.htm"
                  ],
                  "primaryDocDescription": [
                    "Annual report",
                    "Earnings release"
                  ],
                  "items": [
                    "",
                    "2.02,9.01"
                  ],
                  "fileNumber": [
                    " 001-36743 ",
                    " 001-36743 "
                  ]
                },
                "files": [
                  {
                    "name": "CIK0000320193-submissions-001.json",
                    "filingCount": 2,
                    "filingFrom": "2022-01-01",
                    "filingTo": "2023-12-31"
                  },
                  {
                    "name": "CIK0000320193-submissions-002.json",
                    "filingCount": 2,
                    "filingFrom": "2020-01-01",
                    "filingTo": "2021-12-31"
                  }
                ]
              }
            }
            """;

        const string archive1Json = """
            {
              "accessionNumber": [
                "0000320193-23-000002",
                "0000320193-22-000001"
              ],
              "filingDate": [
                "2023-08-01",
                "2022-10-28"
              ],
              "reportDate": [
                "2023-07-01",
                "2022-09-24"
              ],
              "form": [
                "10-Q/A",
                "10-K"
              ],
              "primaryDocument": [
                "archive-overlap.htm",
                "aapl-20220924.htm"
              ],
              "primaryDocDescription": [
                "Overlap archive copy",
                "FY22 10-K"
              ],
              "items": [],
              "fileNumber": ["", "001-36743"]
            }
            """;

        const string archive2Json = """
            {
              "accessionNumber": [
                "0000320193-21-000005",
                "0000320193-20-000001"
              ],
              "filingDate": [
                "2021-05-01",
                "2020-10-30"
              ],
              "reportDate": [
                "2021-03-27",
                "2020-09-26"
              ],
              "form": [
                "10-Q",
                "10-K"
              ],
              "primaryDocument": [
                "aapl-20210327.htm",
                "aapl-20200926.htm"
              ],
              "primaryDocDescription": [
                "Q2 2021 10-Q"
              ]
            }
            """;

        return new Dictionary<string, string>
        {
            [MainPath] = mainJson,
            [Archive1Path] = archive1Json,
            [Archive2Path] = archive2Json,
        };
    }

    private static SecEdgarClient BuildClient(HttpMessageHandler handler) =>
        new(
            new HttpClient(handler),
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string>
                    {
                        ["Sec:ContactEmail"] = "test@example.com",
                        ["Sec:RateLimitPauseSeconds"] = "0",
                    }
                )
                .Build()
        );

    private sealed class PerPathHandler(Dictionary<string, string> bodyByPath) : HttpMessageHandler
    {
        private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);

        public int CallCountFor(string path) => _calls.TryGetValue(path, out var count) ? count : 0;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri.AbsolutePath;
            _calls[path] = CallCountFor(path) + 1;

            if (!bodyByPath.TryGetValue(path, out var body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
            );
        }
    }

    private sealed class SequenceHandler(Queue<string> responses) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            CallCount++;
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responses.Dequeue()),
                }
            );
        }
    }
}
