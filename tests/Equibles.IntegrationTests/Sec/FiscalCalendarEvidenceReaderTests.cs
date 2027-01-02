using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class FiscalCalendarEvidenceReaderTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    [Fact]
    public async Task ReadForArchived_WithoutAStatedPeriod_CannotPlaceItsFigures()
    {
        var files = Substitute.For<IFileManager>();
        var reader = new FiscalCalendarEvidenceReader(
            ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), DbContext)),
            files,
            new InlineXbrlParser()
        );
        var start = new DateOnly(2025, 1, 1);
        var end = new DateOnly(2025, 12, 31);

        var calendar = await reader.ReadForArchived(
            new Document { ReportingDate = new(2026, 3, 1) },
            "1274173",
            [(start, end)],
            CancellationToken.None
        );

        calendar.RefusesCalendar(start, end).Should().BeTrue();
        await files.DidNotReceive().OpenRead(Arg.Any<File>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false, "uncaptured")]
    [InlineData(false, false, "archived")]
    [InlineData(false, false, "standalone")]
    [InlineData(false, false, "missing-content")]
    [InlineData(false, false, "unknown-size")]
    [InlineData(false, false, "oversized")]
    [InlineData(false, false, "missing-calendar")]
    [InlineData(false, false, "wrong-issuer")]
    [InlineData(false, false, "wrong-period")]
    [InlineData(false, false, "conflicting-calendar")]
    [InlineData(false, false, null, 20)]
    [InlineData(false, false, null, 0, true)]
    [InlineData(false, false, null, 0, false, true)]
    public async Task HistoricalGapRetainsItsCalendarAfterNewCalendarAnnualArrives(
        bool secondaryCik,
        bool unknownCurrent,
        string unavailable = null,
        int extraGaps = 0,
        bool standalone = false,
        bool hasUndatedReport = false
    )
    {
        var stock = new EquityIssuer
        {
            Name = "Calendar transition",
            Cik = "0001274173",
            FiscalYearEndMonth = unknownCurrent ? null : 6,
            FiscalYearEndDay = unknownCurrent ? null : 30,
        };
        if (secondaryCik)
            stock.SecondaryCiks = ["0000001234"];
        File NewFile() =>
            new()
            {
                Name = "source",
                Extension = "txt",
                ContentType = "text/plain",
            };
        var oldEnd = new DateOnly(2025, 12, 31);
        var newEnd = new DateOnly(2027, 6, 30);
        var quarterEnd = new DateOnly(2026, 3, 31);
        Document Annual(DateOnly end) =>
            new()
            {
                Issuer = stock,
                Content = NewFile(),
                DocumentType = DocumentType.TenK,
                ReportingForDate = end,
                ReportingDate = end.AddDays(30),
                AccessionNumber = end.ToString("yyyyMMdd"),
            };
        DbContext.AddRange(Annual(oldEnd), Annual(newEnd));
        var cik = secondaryCik ? "0000001234" : stock.Cik;
        var envelope = $$"""
            <html xmlns:dei="http://xbrl.sec.gov/dei/2026"><body>
            <xbrli:context id="q"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">{{cik}}</xbrli:identifier></xbrli:entity>
            <xbrli:period><xbrli:startDate>2026-01-01</xbrli:startDate><xbrli:endDate>2026-03-31</xbrli:endDate></xbrli:period></xbrli:context>
            <ix:nonNumeric name="dei:CurrentFiscalYearEndDate" contextRef="q">--12-31</ix:nonNumeric>
            </body></html>
            """;
        if (standalone)
            envelope = $$"""
                <XBRL>
                <?xml version="1.0"?>
                <xbrl xmlns="http://www.xbrl.org/2003/instance" xmlns:dei="http://xbrl.sec.gov/dei/2026">
                <context id="q"><entity><identifier scheme="http://www.sec.gov/CIK">{{cik}}</identifier></entity>
                <period><startDate>2026-01-01</startDate><endDate>2026-03-31</endDate></period></context>
                <dei:CurrentFiscalYearEndDate contextRef="q">--12-31</dei:CurrentFiscalYearEndDate>
                </xbrl>
                </XBRL>
                """;
        var completeEnvelope = envelope;
        envelope = unavailable switch
        {
            "missing-calendar" => envelope.Replace("dei:CurrentFiscalYearEndDate", "dei:Other"),
            "wrong-issuer" => envelope.Replace(cik, "9999999999"),
            "wrong-period" => envelope.Replace("2026-03-31", "2026-03-30"),
            "conflicting-calendar" => envelope.Replace(
                "</body>",
                "<ix:nonNumeric name=\"dei:CurrentFiscalYearEndDate\" contextRef=\"q\">--06-30</ix:nonNumeric></body>"
            ),
            _ => envelope,
        };
        var bytes = Encoding.UTF8.GetBytes(envelope);
        var quarter = new Document
        {
            Issuer = stock,
            Content = NewFile(),
            DocumentType = DocumentType.TenQ,
            ReportingForDate = quarterEnd,
            ReportingDate = quarterEnd.AddDays(30),
            AccessionNumber = "quarter",
            XbrlStatus =
                unknownCurrent || unavailable == "uncaptured"
                    ? XbrlCaptureStatus.NotChecked
                    : XbrlCaptureStatus.Captured,
            XbrlType =
                unavailable == "standalone" || standalone
                    ? XbrlType.StandaloneXbrl
                    : XbrlType.InlineIxbrl,
            XbrlContent = unavailable == "missing-content" ? null : NewFile(),
            XbrlUncompressedSize =
                unavailable == "unknown-size" ? null
                : unavailable == "oversized" ? 51 * 1024 * 1024
                : bytes.Length,
        };
        DbContext.Add(quarter);
        SecArchiveDocument archive = null;
        if (unavailable == "archived")
        {
            quarter.AccessionNumber = "0001274173-26-000001";
            archive = new SecArchiveDocument
            {
                Document = quarter,
                AccessionNumber = quarter.AccessionNumber,
                FilingDate = quarter.ReportingDate,
                Form = "10-Q",
                FilerCik = "1274173",
            };
            DbContext.Add(archive);
        }
        for (var index = 0; index < extraGaps; index++)
            DbContext.Add(Annual(new DateOnly(2000, 12, 31).AddYears(index)));
        var undatedContent = NewFile();
        if (hasUndatedReport)
        {
            DbContext.Add(
                new Document
                {
                    Issuer = stock,
                    Content = NewFile(),
                    DocumentType = DocumentType.TenK,
                    ReportingDate = new(2026, 6, 1),
                    ReportingForDate = DateOnly.MinValue,
                    AccessionNumber = "undated",
                    XbrlStatus = XbrlCaptureStatus.Captured,
                    XbrlType = XbrlType.InlineIxbrl,
                    XbrlContent = undatedContent,
                    XbrlUncompressedSize = bytes.Length,
                }
            );
        }
        await DbContext.SaveChangesAsync();
        var files = Substitute.For<IFileManager>();
        var compressed = GzipCompressor.Compress(bytes);
        files.OpenRead(Arg.Any<File>()).Returns(_ => new MemoryStream(compressed, writable: false));
        if (hasUndatedReport)
        {
            files
                .OpenRead(Arg.Is<File>(file => file.Id == undatedContent.Id))
                .Returns<Task<Stream>>(_ => throw new IOException("Missing envelope"));
        }
        var scopes = ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), DbContext));
        var sut = new FiscalCalendarEvidenceReader(scopes, files, new InlineXbrlParser());
        var calendar = await sut.Read(
            stock.Id,
            [(new(2025, 1, 1), oldEnd), (new(2026, 7, 1), newEnd)],
            CancellationToken.None
        );
        if (unknownCurrent)
        {
            calendar.RequiresHistoricalEvidence.Should().BeFalse();
            calendar.RefusesCalendar(new(2026, 1, 1), quarterEnd).Should().BeFalse();
            await files.DidNotReceive().OpenRead(Arg.Any<File>());
        }
        else if (unavailable != null)
        {
            calendar.RequiresHistoricalEvidence.Should().BeTrue();
            calendar.RefusesCalendar(new(2026, 1, 1), quarterEnd).Should().BeTrue();
            calendar.Resolve(new(2026, 1, 1), quarterEnd).Should().BeNull();
            calendar.Resolve(new(2025, 1, 1), oldEnd).Should().Be((2025, SecFiscalPeriod.FullYear));
            calendar.RefusesCalendar(new(2025, 1, 1), oldEnd).Should().BeFalse();

            if (archive != null)
                DbContext.Remove(archive);
            quarter.XbrlStatus = XbrlCaptureStatus.Captured;
            quarter.XbrlType = XbrlType.InlineIxbrl;
            if (quarter.XbrlContent == null)
            {
                quarter.XbrlContent = NewFile();
                DbContext.Add(quarter.XbrlContent);
            }
            var completeBytes = Encoding.UTF8.GetBytes(completeEnvelope);
            quarter.XbrlUncompressedSize = completeBytes.Length;
            await DbContext.SaveChangesAsync();
            var completeCompressed = GzipCompressor.Compress(completeBytes);
            files
                .OpenRead(Arg.Any<File>())
                .Returns(_ => new MemoryStream(completeCompressed, writable: false));
            var recovered = await sut.Read(
                stock.Id,
                [(new(2025, 1, 1), oldEnd), (new(2026, 7, 1), newEnd)],
                CancellationToken.None
            );
            recovered.Fingerprint.Should().NotBe(calendar.Fingerprint);
            recovered.Resolve(new(2026, 1, 1), quarterEnd).Should().Be((2026, SecFiscalPeriod.Q1));
        }
        else
        {
            calendar.Resolve(new(2026, 1, 1), quarterEnd).Should().Be((2026, SecFiscalPeriod.Q1));
            calendar.Resolve(quarterEnd, quarterEnd).Should().Be((2026, SecFiscalPeriod.Q1));
        }
    }

    [Fact]
    public async Task FundAnnualSpansOnItsOwnCalendarLeaveTheFingerprintAsBefore()
    {
        // A fund that never changed its year end gains nothing from its N-CSR spans, and must not import again.
        var stock = new EquityIssuer
        {
            Name = "Closed-end fund",
            Cik = "0000000021",
            FiscalYearEndMonth = 12,
            FiscalYearEndDay = 31,
        };
        Document Fund(DateOnly end) =>
            new()
            {
                Issuer = stock,
                Content = new File
                {
                    Name = "n-csr",
                    Extension = "txt",
                    ContentType = "text/plain",
                },
                DocumentType = DocumentType.NCsr,
                ReportingForDate = end,
                ReportingDate = end.AddDays(60),
                AccessionNumber = end.ToString("yyyyMMdd"),
            };
        DbContext.AddRange(Fund(new DateOnly(2024, 12, 31)), Fund(new DateOnly(2025, 12, 31)));
        await DbContext.SaveChangesAsync();
        var scopes = ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), DbContext));
        var sut = new FiscalCalendarEvidenceReader(
            scopes,
            Substitute.For<IFileManager>(),
            new InlineXbrlParser()
        );

        var calendar = await sut.Read(
            stock.Id,
            [(new(2025, 1, 1), new(2025, 12, 31))],
            CancellationToken.None
        );

        calendar.RequiresHistoricalEvidence.Should().BeFalse();
        calendar.Fingerprint.Should().Be(new HistoricalFiscalCalendar([], [], 12, 31).Fingerprint);
    }

    [Fact]
    public async Task Read_ArchivedAnnualSpan_LeavesCalendarFingerprintUnchanged()
    {
        var stock = new EquityIssuer
        {
            Name = "Calendar filer",
            Cik = "0000000022",
            FiscalYearEndMonth = 6,
            FiscalYearEndDay = 30,
        };
        var document = new Document
        {
            Issuer = stock,
            Content = new File
            {
                Name = "annual",
                Extension = "txt",
                ContentType = "text/plain",
            },
            DocumentType = DocumentType.TenK,
            ReportingDate = new(2026, 2, 20),
            ReportingForDate = new(2025, 12, 31),
            AccessionNumber = "0000000022-26-000001",
        };
        var archive = new SecArchiveDocument
        {
            Document = document,
            AccessionNumber = document.AccessionNumber,
            FilingDate = document.ReportingDate,
            Form = "10-K",
            FilerCik = "22",
        };
        DbContext.Add(archive);
        await DbContext.SaveChangesAsync();
        var scopes = ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), DbContext));
        var reader = new FiscalCalendarEvidenceReader(
            scopes,
            Substitute.For<IFileManager>(),
            new InlineXbrlParser()
        );
        var annual = new[] { (new DateOnly(2025, 1, 1), document.ReportingForDate) };

        var archived = await reader.Read(stock.Id, annual, CancellationToken.None);
        DbContext.Remove(archive);
        await DbContext.SaveChangesAsync();
        var live = await reader.Read(stock.Id, annual, CancellationToken.None);

        archived.RequiresHistoricalEvidence.Should().BeFalse();
        archived.Fingerprint.Should().Be(new HistoricalFiscalCalendar([], [], 6, 30).Fingerprint);
        live.RequiresHistoricalEvidence.Should().BeTrue();
        live.Fingerprint.Should().NotBe(archived.Fingerprint);
    }

    [Fact]
    public async Task Read_SharedCompanyFactsSpan_WaitsForTheCoverAndBelongsOnlyToTheFiler()
    {
        var subsidiary = new EquityIssuer
        {
            Name = "Subsidiary",
            Cik = "201533",
            FiscalYearEndMonth = 6,
            FiscalYearEndDay = 30,
        };
        var parent = new EquityIssuer { Name = "Parent", Cik = "811156" };
        Document Copy(EquityIssuer issuer) =>
            new()
            {
                Issuer = issuer,
                Content = new File
                {
                    Name = "annual",
                    Extension = "txt",
                    ContentType = "text/plain",
                },
                DocumentType = DocumentType.TenK,
                ReportingDate = new(2026, 2, 20),
                ReportingForDate = new(2025, 12, 31),
                AccessionNumber = "0000811156-26-000001",
            };
        var parentCopy = Copy(parent);
        var subsidiaryCopy = Copy(subsidiary);
        var archiveCopy = Copy(subsidiary);
        archiveCopy.AccessionNumber = "0000201533-25-000001";
        archiveCopy.DocumentType = DocumentType.TenQ;
        archiveCopy.ReportingForDate = new(2025, 9, 30);
        archiveCopy.ReportingDate = new(2025, 11, 3);
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" };
        FinancialFact Span(Document copy) =>
            new()
            {
                Issuer = copy.Issuer,
                Document = copy,
                FinancialConcept = concept,
                Unit = "USD",
                Value = 100m,
                PeriodStart = new(2025, 1, 1),
                PeriodEnd = copy.ReportingForDate,
                PeriodType = FactPeriodType.Duration,
                Form = copy.DocumentType,
                FiledDate = copy.ReportingDate,
                AccessionNumber = copy.AccessionNumber,
                Source = FinancialFactSource.CompanyFacts,
            };
        DbContext.AddRange(
            Span(subsidiaryCopy),
            new SecArchiveDocument
            {
                Document = archiveCopy,
                AccessionNumber = archiveCopy.AccessionNumber,
                FilingDate = archiveCopy.ReportingDate,
                Form = "10-Q",
                FilerCik = "201533",
            }
        );
        await DbContext.SaveChangesAsync();
        var scopes = ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), DbContext));
        var reader = new FiscalCalendarEvidenceReader(
            scopes,
            Substitute.For<IFileManager>(),
            new InlineXbrlParser()
        );

        var unshared = await reader.Read(subsidiary.Id, [], CancellationToken.None);
        unshared.RequiresHistoricalEvidence.Should().BeTrue();
        var archivedUnshared = await reader.ReadForArchived(
            archiveCopy,
            "201533",
            [],
            CancellationToken.None
        );
        archivedUnshared
            .Resolve(new(2025, 1, 1), subsidiaryCopy.ReportingForDate)
            .Should()
            .Be((2025, SecFiscalPeriod.FullYear));

        DbContext.Add(Span(parentCopy));
        await DbContext.SaveChangesAsync();
        var waiting = await reader.Read(subsidiary.Id, [], CancellationToken.None);
        waiting.RequiresHistoricalEvidence.Should().BeFalse();
        var archivedWaiting = await reader.ReadForArchived(
            archiveCopy,
            "201533",
            [],
            CancellationToken.None
        );
        archivedWaiting.Resolve(new(2025, 1, 1), subsidiaryCopy.ReportingForDate).Should().BeNull();

        DbContext.Add(
            new IssuerCoverStatement
            {
                Document = parentCopy,
                Issuer = parent,
                Form = parentCopy.DocumentType,
                FiledDate = parentCopy.ReportingDate,
                AccessionNumber = parentCopy.AccessionNumber,
                RegistrantRole = FilingRegistrantRole.Filer,
            }
        );
        parent.FiscalYearEndMonth = 6;
        parent.FiscalYearEndDay = 30;
        await DbContext.SaveChangesAsync();

        var refused = await reader.Read(subsidiary.Id, [], CancellationToken.None);
        refused.Fingerprint.Should().Be(waiting.Fingerprint);
        var filer = await reader.Read(parent.Id, [], CancellationToken.None);
        filer.RequiresHistoricalEvidence.Should().BeTrue();
    }

    [Fact]
    public async Task Read_FactsStoredFromAnArchivedReport_LeaveCalendarFingerprintUnchanged()
    {
        var end = new DateOnly(2025, 12, 31);
        var stock = new EquityIssuer
        {
            Name = "Calendar filer",
            Cik = "0000000023",
            FiscalYearEndMonth = 12,
            FiscalYearEndDay = 31,
        };
        Document Annual(int number) =>
            new()
            {
                Issuer = stock,
                Content = new File
                {
                    Name = "annual",
                    Extension = "txt",
                    ContentType = "text/plain",
                },
                DocumentType = DocumentType.TenK,
                ReportingDate = end.AddDays(50 + number),
                ReportingForDate = end,
                AccessionNumber = $"0000000023-26-{number:D6}",
            };
        var archived = Annual(2);
        DbContext.AddRange(
            Annual(1),
            new SecArchiveDocument
            {
                Document = archived,
                AccessionNumber = archived.AccessionNumber,
                FilingDate = archived.ReportingDate,
                Form = "10-K",
                FilerCik = "23",
            }
        );
        await DbContext.SaveChangesAsync();
        var reader = new FiscalCalendarEvidenceReader(
            ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), DbContext)),
            Substitute.For<IFileManager>(),
            new InlineXbrlParser()
        );
        var annual = new[] { (new DateOnly(2025, 1, 1), end) };
        var before = await reader.Read(stock.Id, annual, CancellationToken.None);

        // The same year, begun three days later.
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = stock.Id,
                FinancialConcept = new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = "Revenues",
                },
                DocumentId = archived.Id,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new(2025, 1, 4),
                PeriodEnd = end,
                Value = 1,
                Form = DocumentType.TenK,
                FiledDate = archived.ReportingDate,
                AccessionNumber = archived.AccessionNumber,
                DimensionsKey = "",
                Source = FinancialFactSource.FilingXbrl,
            }
        );
        await DbContext.SaveChangesAsync();
        var after = await reader.Read(stock.Id, annual, CancellationToken.None);

        after.Fingerprint.Should().Be(before.Fingerprint);
    }

    [Fact]
    public async Task EvidenceCheckpointRearmsCompletedAndExhaustedXbrlDocuments()
    {
        var stock = new EquityIssuer { Name = "Replay", Cik = "0000000011" };
        DbContext.Add(stock);
        await DbContext.SaveChangesAsync();
        var checkpoint = new FinancialFactsSyncStatus
        {
            Issuer = stock,
            CalendarEvidenceFingerprint = new string('a', 64),
            LastCheckedAt = DateTime.UtcNow,
        };
        var document = new Document
        {
            Issuer = stock,
            Content = new File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
            },
            DocumentType = DocumentType.TenQ,
            AccessionNumber = "replay",
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion,
            XbrlCalendarEvidenceFingerprint = checkpoint.CalendarEvidenceFingerprint,
            XbrlFactsAttempts = Document.MaxXbrlFactsAttempts,
        };
        DbContext.AddRange(checkpoint, document);
        await DbContext.SaveChangesAsync();
        IQueryable<Document> Due() =>
            XbrlFactsExtractionWorker.SelectDueDocuments(
                DbContext.Set<Document>(),
                DbContext.Set<FinancialFactsSyncStatus>(),
                DbContext.Set<IssuerSecurityRegistration>(),
                DbContext.Set<FinancialFact>()
            );
        (await Due().CountAsync()).Should().Be(0);
        checkpoint.CalendarEvidenceFingerprint = new string('b', 64);
        await DbContext.SaveChangesAsync();
        (await Due().SingleAsync()).Id.Should().Be(document.Id);
        document.XbrlCalendarEvidenceFingerprint = checkpoint.CalendarEvidenceFingerprint;
        document.XbrlFactsVersion = 0;
        document.XbrlFactsAttempts = 1;
        await DbContext.SaveChangesAsync();
        (await Due().CountAsync()).Should().Be(1);
        document.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        await DbContext.SaveChangesAsync();
        (await Due().CountAsync()).Should().Be(1, "an earlier version counted those attempts");
        document.XbrlFactsAttemptVersion = XbrlFactExtractionService.CurrentVersion;
        await DbContext.SaveChangesAsync();
        (await Due().CountAsync()).Should().Be(0);
    }
}
