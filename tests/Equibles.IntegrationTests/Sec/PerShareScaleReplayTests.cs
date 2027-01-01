using System.Data.Common;
using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class PerShareScaleReplayTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string BasicEps = "BasicEarningsLossPerShare";
    private const string DividendPerShare = "DividendsRecognisedAsDistributionsToOwnersPerShare";

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Due_CapturedSql_ReadsFinancialFactOncePerCommandFilteredByIssuer()
    {
        await using (var seed = fixture.CreateDbContext())
        {
            var eps = SeedConcept(seed, BasicEps);
            var issuerA = SeedIssuer(seed, "Issuer A");
            var issuerB = SeedIssuer(seed, "Issuer B");

            var jsonCopy = SeedDocument(
                seed,
                issuerA,
                "ACC-A-JSON",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            var referenceA = SeedDocument(
                seed,
                issuerA,
                "ACC-A-REF",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.CurrentVersion
            );
            SeedFact(seed, issuerA, eps, jsonCopy, "EUR/shares", 2024, 1470m);
            SeedFact(seed, issuerA, eps, referenceA, "EUR/shares", 2024, 1.47m);

            var inlineMinor = SeedDocument(
                seed,
                issuerB,
                "ACC-B-INLINE",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.FirstMinorUnitReplayVersion
            );
            var referenceB = SeedDocument(
                seed,
                issuerB,
                "ACC-B-REF",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.CurrentVersion
            );
            SeedFact(seed, issuerB, eps, inlineMinor, "EUR/shares", 2024, -2.14m);
            SeedFact(seed, issuerB, eps, referenceB, "EUR/shares", 2024, -0.0214m);

            await seed.SaveChangesAsync();
        }

        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );

        var due = await PerShareScaleReplay.Due(
            context,
            new DocumentRepository(context).GetLiveDocuments(),
            CancellationToken.None
        );

        due.Should().HaveCount(2);
        var factCommands = capture
            .Commands.Where(sql => sql.Contains("\"FinancialFact\"", StringComparison.Ordinal))
            .ToList();
        factCommands.Should().NotBeEmpty();
        foreach (var sql in factCommands)
        {
            Regex
                .Matches(sql, "\"FinancialFact\"")
                .Count.Should()
                .Be(1, because: $"each FinancialFact read must not self-join:\n{sql}");
            var whereIndex = sql.IndexOf("WHERE ", StringComparison.OrdinalIgnoreCase);
            whereIndex.Should().BeGreaterThanOrEqualTo(0, because: $"command must filter:\n{sql}");
            sql[whereIndex..]
                .Should()
                .Contain(
                    "\"EquityIssuerId\"",
                    because: $"each FinancialFact read must filter by issuer:\n{sql}"
                );
        }
    }

    [Fact]
    public async Task Due_SmallBatchSizeWithFiveCompanies_FindsMatchesInFirstMiddleAndLastBatchWithoutCrossCompanyPairing()
    {
        Guid firstBatchMatchId;
        Guid middleBatchMatchId;
        Guid lastBatchMatchId;
        await using (var seed = fixture.CreateDbContext())
        {
            var eps = SeedConcept(seed, BasicEps);
            var dividend = SeedConcept(seed, DividendPerShare);

            // Deterministic IDs place issuers 1-2 in the first batch, 3-4 in the middle, and 5 in the last.
            var issuer1 = SeedIssuer(
                seed,
                "Issuer 1",
                Guid.Parse("00000001-0000-0000-0000-000000000001")
            );
            var issuer2 = SeedIssuer(
                seed,
                "Issuer 2",
                Guid.Parse("00000002-0000-0000-0000-000000000002")
            );
            var issuer3 = SeedIssuer(
                seed,
                "Issuer 3",
                Guid.Parse("00000003-0000-0000-0000-000000000003")
            );
            var issuer4 = SeedIssuer(
                seed,
                "Issuer 4",
                Guid.Parse("00000004-0000-0000-0000-000000000004")
            );
            var issuer5 = SeedIssuer(
                seed,
                "Issuer 5",
                Guid.Parse("00000005-0000-0000-0000-000000000005")
            );

            // Batch 1 (issuer 1): copies match (1000x).
            var match1 = SeedDocument(
                seed,
                issuer1,
                "ACC-B1-LARGE",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            var ref1 = SeedDocument(
                seed,
                issuer1,
                "ACC-B1-SMALL",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.CurrentVersion
            );
            SeedFact(seed, issuer1, eps, match1, "EUR/shares", 2024, 1470m);
            SeedFact(seed, issuer1, eps, ref1, "EUR/shares", 2024, 1.47m);
            firstBatchMatchId = match1.Id;

            // Batch 1 (issuer 2): only the larger figure; shares concept/unit/period with issuer 1 (same batch)
            // and issuer 4 (another batch), and must never pair with either.
            var crossLarge = SeedDocument(
                seed,
                issuer2,
                "ACC-B2-CROSS-LARGE",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            SeedFact(seed, issuer2, eps, crossLarge, "EUR/shares", 2024, 1470m);

            // Batch 2 (issuer 3): hundredfold match (inline EPS).
            var match3 = SeedDocument(
                seed,
                issuer3,
                "ACC-B3-LARGE",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.FirstMinorUnitReplayVersion
            );
            var ref3 = SeedDocument(
                seed,
                issuer3,
                "ACC-B3-SMALL",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.CurrentVersion
            );
            SeedFact(seed, issuer3, eps, match3, "EUR/shares", 2024, -2.14m);
            SeedFact(seed, issuer3, eps, ref3, "EUR/shares", 2024, -0.0214m);
            middleBatchMatchId = match3.Id;

            // Batch 2 (issuer 4): only the smaller figure matching issuer 2's concept/unit/period.
            var crossSmall = SeedDocument(
                seed,
                issuer4,
                "ACC-B4-CROSS-SMALL",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            SeedFact(seed, issuer4, eps, crossSmall, "EUR/shares", 2024, 1.47m);

            // Batch 3 (issuer 5): copies match (1,000,000x) on another per-share concept.
            var match5 = SeedDocument(
                seed,
                issuer5,
                "ACC-B5-LARGE",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            var ref5 = SeedDocument(
                seed,
                issuer5,
                "ACC-B5-SMALL",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.CurrentVersion
            );
            SeedFact(seed, issuer5, dividend, match5, "GBP/shares", 2024, 6_560_000m);
            SeedFact(seed, issuer5, dividend, ref5, "GBP/shares", 2024, 6.56m);
            lastBatchMatchId = match5.Id;

            await seed.SaveChangesAsync();
        }

        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );

        var due = await PerShareScaleReplay.Due(
            context,
            new DocumentRepository(context).GetLiveDocuments(),
            batchSize: 2,
            CancellationToken.None
        );

        due.Should().BeEquivalentTo([firstBatchMatchId, middleBatchMatchId, lastBatchMatchId]);
        capture
            .Commands.Count(sql => sql.Contains("\"FinancialFact\"", StringComparison.Ordinal))
            .Should()
            .Be(3);
    }

    [Fact]
    public async Task Due_AlreadyReadArchivedOrDocumentlessFigure_CountsAsSmallerSide()
    {
        Guid dueFromAlreadyRead;
        Guid dueFromDocumentless;
        Guid dueFromArchived;
        await using (var seed = fixture.CreateDbContext())
        {
            var eps = SeedConcept(seed, BasicEps);

            var issuerRead = SeedIssuer(seed, "Issuer AlreadyRead");
            var dueA = SeedDocument(
                seed,
                issuerRead,
                "ACC-READ-LARGE",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            var alreadyRead = SeedDocument(
                seed,
                issuerRead,
                "ACC-READ-SMALL",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.CurrentVersion
            );
            SeedFact(seed, issuerRead, eps, dueA, "EUR/shares", 2024, 1470m);
            SeedFact(seed, issuerRead, eps, alreadyRead, "EUR/shares", 2024, 1.47m);
            dueFromAlreadyRead = dueA.Id;

            var issuerDocumentless = SeedIssuer(seed, "Issuer Documentless");
            var dueB = SeedDocument(
                seed,
                issuerDocumentless,
                "ACC-NODOC-LARGE",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.FirstMinorUnitReplayVersion
            );
            SeedFact(seed, issuerDocumentless, eps, dueB, "USD/shares", 2024, -2.14m);
            SeedFact(
                seed,
                issuerDocumentless,
                eps,
                documentId: null,
                accessionNumber: "ACC-NODOC-SMALL",
                unit: "USD/shares",
                year: 2024,
                value: -0.0214m,
                source: FinancialFactSource.CompanyFacts
            );
            dueFromDocumentless = dueB.Id;

            var issuerArchived = SeedIssuer(seed, "Issuer Archived");
            var dueC = SeedDocument(
                seed,
                issuerArchived,
                "ACC-ARCH-LARGE",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            var archived = SeedDocument(
                seed,
                issuerArchived,
                "ACC-ARCH-SMALL",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            seed.Add(
                new SecArchiveDocument
                {
                    DocumentId = archived.Id,
                    AccessionNumber = archived.AccessionNumber,
                    FilingDate = archived.ReportingDate,
                    Form = "ESEF",
                    FilerCik = "1",
                }
            );
            SeedFact(seed, issuerArchived, eps, dueC, "EUR/shares", 2024, 1470m);
            SeedFact(seed, issuerArchived, eps, archived, "EUR/shares", 2024, 1.47m);
            dueFromArchived = dueC.Id;

            await seed.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var due = await PerShareScaleReplay.Due(
            context,
            new DocumentRepository(context).GetLiveDocuments(),
            CancellationToken.None
        );

        due.Should().BeEquivalentTo([dueFromAlreadyRead, dueFromDocumentless, dueFromArchived]);
    }

    [Fact]
    public async Task Due_TwoDueDocumentsSharingAccession_PicksBothOnceEvenWhenBothRulesMatch()
    {
        Guid firstId;
        Guid secondId;
        await using (var seed = fixture.CreateDbContext())
        {
            var eps = SeedConcept(seed, BasicEps);
            var issuer = SeedIssuer(seed, "Issuer Shared");
            const string sharedAccession = "ACC-SHARED-001";

            var first = SeedDocument(
                seed,
                issuer,
                sharedAccession,
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            var second = SeedDocument(
                seed,
                issuer,
                sharedAccession,
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            var thousandWitness = SeedDocument(
                seed,
                issuer,
                "ACC-WITNESS-1000",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.CurrentVersion
            );
            var hundredWitness = SeedDocument(
                seed,
                issuer,
                "ACC-WITNESS-100",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.CurrentVersion
            );
            SeedFact(seed, issuer, eps, first, "EUR/shares", 2024, 1470m);
            SeedFact(seed, issuer, eps, thousandWitness, "EUR/shares", 2024, 1.47m);
            SeedFact(seed, issuer, eps, hundredWitness, "EUR/shares", 2024, 14.70m);

            firstId = first.Id;
            secondId = second.Id;
            await seed.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var due = await PerShareScaleReplay.Due(
            context,
            new DocumentRepository(context).GetLiveDocuments(),
            CancellationToken.None
        );

        due.Should().OnlyHaveUniqueItems().And.BeEquivalentTo([firstId, secondId]);
    }

    [Fact]
    public async Task Due_DecimalMultiplicationOverflow_HandlesBoundsWithoutThrowing()
    {
        Guid upperOverflowMatchId;
        Guid millionUpperOverflowMatchId;
        await using (var seed = fixture.CreateDbContext())
        {
            var eps = SeedConcept(seed, BasicEps);

            // Upper bound (smaller * 1100) overflows decimal; lower bound (smaller * 900) passes.
            var issuerUpperPass = SeedIssuer(seed, "Issuer UpperPass");
            var upperPass = SeedDocument(
                seed,
                issuerUpperPass,
                "ACC-OVF-UPPER-PASS",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            SeedFact(
                seed,
                issuerUpperPass,
                eps,
                upperPass,
                "EUR/shares",
                2024,
                75_000_000_000_000_000_000_000_000_000m
            );
            SeedFact(
                seed,
                issuerUpperPass,
                eps,
                documentId: null,
                accessionNumber: "ACC-OVF-UPPER-PASS-REF",
                unit: "EUR/shares",
                year: 2024,
                value: 80_000_000_000_000_000_000_000_000m
            );
            upperOverflowMatchId = upperPass.Id;

            // Upper bound (smaller * 1_100_000) overflows decimal; lower bound (smaller * 900_000) passes.
            var issuerMillionPass = SeedIssuer(seed, "Issuer MillionPass");
            var millionPass = SeedDocument(
                seed,
                issuerMillionPass,
                "ACC-OVF-MILLION-PASS",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            SeedFact(
                seed,
                issuerMillionPass,
                eps,
                millionPass,
                "EUR/shares",
                2024,
                75_000_000_000_000_000_000_000_000_000m
            );
            SeedFact(
                seed,
                issuerMillionPass,
                eps,
                documentId: null,
                accessionNumber: "ACC-OVF-MILLION-PASS-REF",
                unit: "EUR/shares",
                year: 2024,
                value: 80_000_000_000_000_000_000_000m
            );
            millionUpperOverflowMatchId = millionPass.Id;

            // Upper bound overflows, but lower bound (7.2e28) fails against 7.0e28.
            var issuerUpperFail = SeedIssuer(seed, "Issuer UpperFail");
            var upperFail = SeedDocument(
                seed,
                issuerUpperFail,
                "ACC-OVF-UPPER-FAIL",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            SeedFact(
                seed,
                issuerUpperFail,
                eps,
                upperFail,
                "EUR/shares",
                2024,
                70_000_000_000_000_000_000_000_000_000m
            );
            SeedFact(
                seed,
                issuerUpperFail,
                eps,
                documentId: null,
                accessionNumber: "ACC-OVF-UPPER-FAIL-REF",
                unit: "EUR/shares",
                year: 2024,
                value: 80_000_000_000_000_000_000_000_000m
            );

            // Lower bound (smaller * 900 = 9e28) overflows decimal: must not match and must not throw.
            var issuerLowerOverflow = SeedIssuer(seed, "Issuer LowerOverflow");
            var lowerOverflow = SeedDocument(
                seed,
                issuerLowerOverflow,
                "ACC-OVF-LOWER",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            SeedFact(
                seed,
                issuerLowerOverflow,
                eps,
                lowerOverflow,
                "EUR/shares",
                2024,
                decimal.MaxValue
            );
            SeedFact(
                seed,
                issuerLowerOverflow,
                eps,
                documentId: null,
                accessionNumber: "ACC-OVF-LOWER-REF",
                unit: "EUR/shares",
                year: 2024,
                value: 100_000_000_000_000_000_000_000_000m
            );

            // Exact hundredfold (smaller * 100 = 1e29) overflows decimal: must not match and must not throw.
            var issuerHundredOverflow = SeedIssuer(seed, "Issuer HundredOverflow");
            var hundredOverflow = SeedDocument(
                seed,
                issuerHundredOverflow,
                "ACC-OVF-HUNDRED",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.FirstMinorUnitReplayVersion
            );
            SeedFact(
                seed,
                issuerHundredOverflow,
                eps,
                hundredOverflow,
                "EUR/shares",
                2024,
                decimal.MaxValue
            );
            SeedFact(
                seed,
                issuerHundredOverflow,
                eps,
                documentId: null,
                accessionNumber: "ACC-OVF-HUNDRED-REF",
                unit: "EUR/shares",
                year: 2024,
                value: 1_000_000_000_000_000_000_000_000_000m
            );

            await seed.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var due = await PerShareScaleReplay.Due(
            context,
            new DocumentRepository(context).GetLiveDocuments(),
            CancellationToken.None
        );

        due.Should().BeEquivalentTo([upperOverflowMatchId, millionUpperOverflowMatchId]);
    }

    [Fact]
    public async Task Due_NoDueDocuments_ReadsNoFactsAndRestoresCommandTimeout()
    {
        await using (var seed = fixture.CreateDbContext())
        {
            var eps = SeedConcept(seed, BasicEps);
            var issuer = SeedIssuer(seed, "Issuer Done");
            var current = SeedDocument(
                seed,
                issuer,
                "ACC-CURRENT",
                XbrlType.InlineIxbrl,
                XbrlFactExtractionService.CurrentVersion
            );
            // A JSON report at FirstMinorUnitReplayVersion satisfies neither copies nor hundredfold.
            var ineligibleJson = SeedDocument(
                seed,
                issuer,
                "ACC-JSON-V23",
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.FirstMinorUnitReplayVersion
            );
            var noAccession = SeedDocument(
                seed,
                issuer,
                accessionNumber: null,
                XbrlType.JsonXbrl,
                XbrlFactExtractionService.PerShareScaleReplayVersion - 1
            );
            SeedFact(seed, issuer, eps, current, "EUR/shares", 2024, 1.47m);
            SeedFact(seed, issuer, eps, ineligibleJson, "EUR/shares", 2024, 147m);
            _ = noAccession;

            await seed.SaveChangesAsync();
        }

        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        context.Database.SetCommandTimeout(42);

        var due = await PerShareScaleReplay.Due(
            context,
            new DocumentRepository(context).GetLiveDocuments(),
            CancellationToken.None
        );

        due.Should().BeEmpty();
        capture
            .Commands.Should()
            .NotContain(sql => sql.Contains("\"FinancialFact\"", StringComparison.Ordinal));
        context.Database.GetCommandTimeout().Should().Be(42);
    }

    private static FinancialConcept SeedConcept(EquiblesFinancialDbContext db, string tag)
    {
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = tag };
        db.Add(concept);
        return concept;
    }

    private static EquityIssuer SeedIssuer(
        EquiblesFinancialDbContext db,
        string name,
        Guid? id = null
    )
    {
        var issuer = new EquityIssuer
        {
            Id = id ?? Guid.NewGuid(),
            Name = name,
            FiscalYearEndMonth = 12,
            FiscalYearEndDay = 31,
        };
        db.Add(issuer);
        return issuer;
    }

    private static Document SeedDocument(
        EquiblesFinancialDbContext db,
        EquityIssuer issuer,
        string accessionNumber,
        XbrlType xbrlType,
        int factsVersion
    )
    {
        var document = new Document
        {
            Issuer = issuer,
            Content = new File
            {
                Name = "report",
                Extension = "txt",
                ContentType = "text/plain",
                Size = 1,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
            },
            DocumentType = DocumentType.EsefAnnualReport,
            ReportingForDate = new DateOnly(2024, 12, 31),
            ReportingDate = new DateOnly(2025, 3, 31),
            AccessionNumber = accessionNumber,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = xbrlType,
            XbrlFactsVersion = factsVersion,
        };
        db.Add(document);
        return document;
    }

    private static void SeedFact(
        EquiblesFinancialDbContext db,
        EquityIssuer issuer,
        FinancialConcept concept,
        Document document,
        string unit,
        int year,
        decimal value,
        FinancialFactSource source = FinancialFactSource.FilingXbrl
    ) =>
        SeedFact(
            db,
            issuer,
            concept,
            document.Id,
            document.AccessionNumber,
            unit,
            year,
            value,
            source
        );

    private static void SeedFact(
        EquiblesFinancialDbContext db,
        EquityIssuer issuer,
        FinancialConcept concept,
        Guid? documentId,
        string accessionNumber,
        string unit,
        int year,
        decimal value,
        FinancialFactSource source = FinancialFactSource.FilingXbrl
    )
    {
        db.Add(
            new FinancialFact
            {
                EquityIssuerId = issuer.Id,
                FinancialConceptId = concept.Id,
                DocumentId = documentId,
                Unit = unit,
                Value = value,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(year, 1, 1),
                PeriodEnd = new DateOnly(year, 12, 31),
                FiscalYear = year,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.EsefAnnualReport,
                FiledDate = new DateOnly(year + 1, 3, 31),
                AccessionNumber = accessionNumber,
                DimensionsKey = "",
                Source = source,
            }
        );
    }

    private sealed class CommandCapture : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
