using System.Text.Json;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

// The facts sweep and the statement parser keep their progress on the same document row. Here they meet on the
// subsidiary's copy, whose attempts are spent and whose parent's copy has no envelope: each runs while the other has
// the filing open, neither may write over the other's progress, and no figure of the parent may come out.
public partial class CoRegistrantFiguresTests
{
    private const string OwnMember = "cms:ConsumersEnergyCompanyMember";
    private const decimal OwnAssetsInMillions = OwnAssets / 1_000_000m;

    [Theory]
    [InlineData(XbrlCaptureStatus.NotPresent, false)]
    [InlineData(XbrlCaptureStatus.NotPresent, true)]
    [InlineData(XbrlCaptureStatus.NotChecked, false)]
    [InlineData(XbrlCaptureStatus.NotChecked, true)]
    public async Task Sweep_BesideTheStatementParser_KeepsWhatBothStored(
        XbrlCaptureStatus parentCopyStatus,
        bool parserRunsDuringTheRead
    )
    {
        var (subsidiary, copy) = await SeedSpentCopyWithStatements(parentCopyStatus);
        var reads = new List<Guid>();
        var parses = 0;

        await Sweep(
            reads,
            async () =>
            {
                if (!parserRunsDuringTheRead)
                    return;
                parses++;
                var claimed = await CurrentDocument(copy);
                (claimed.XbrlFactsAttempts, claimed.XbrlFactsAttemptVersion)
                    .Should()
                    .Be((1, XbrlFactExtractionService.CurrentVersion), "the sweep's claim is open");
                await Parse();
                (await CurrentDocument(copy))
                    .ReportedStatementsOwnershipKey.Should()
                    .Be(ReportedStatementOwnership.AwaitingCover);
            }
        );

        reads.Should().ContainSingle();
        parses.Should().Be(parserRunsDuringTheRead ? 1 : 0);
        await AssertReadOnce(copy);
        (await CurrentDocument(copy))
            .ReportedStatementsOwnershipKey.Should()
            .Be(ReportedStatementOwnership.AwaitingCover, "the cover names a second registrant");
        (await ReadableStatements()).Should().BeEmpty("the parser has not seen the cover yet");

        await Parse();
        await AssertOwnFiguresOnly(subsidiary, copy);

        await Sweep(reads);
        reads.Should().ContainSingle("neither reader makes the filing due for the other again");
    }

    [Theory]
    [InlineData(XbrlCaptureStatus.NotPresent)]
    [InlineData(XbrlCaptureStatus.NotChecked)]
    public async Task Parse_BesideTheFactsSweep_KeepsWhatBothStored(
        XbrlCaptureStatus parentCopyStatus
    )
    {
        var (subsidiary, copy) = await SeedSpentCopyWithStatements(parentCopyStatus);
        // An earlier read stored the cover, so the parser has an owner to prove while the replay is still owed.
        await Extract(copy);
        await SpendAttempts(copy);
        var reads = new List<Guid>();
        var opened = 0;

        await Parse(async () =>
        {
            if (opened++ > 0)
                return;
            await Sweep(reads);
            await AssertReadOnce(copy);
        });

        opened.Should().Be(2, "the parser opens the pages, then the envelope");
        reads.Should().ContainSingle();
        await AssertOwnFiguresOnly(subsidiary, copy);
    }

    private async Task<(Guid Subsidiary, Guid Copy)> SeedSpentCopyWithStatements(
        XbrlCaptureStatus parentCopyStatus
    )
    {
        var (parent, subsidiary) = await SeedCompanies();
        var copy = await SeedCopy(subsidiary);
        await SeedCopy(parent, status: parentCopyStatus);
        await SeedFact(subsidiary, copy, FinancialFactSource.CompanyFacts, ParentAssets);
        await Import(subsidiary, ParentFigures());
        await KeepCalendarOfLastRead(subsidiary);
        await SpendAttempts(copy);

        var pages = Stored("reported-statements", StatementPages());
        await using var db = fixture.CreateDbContext();
        db.Add(pages);
        var document = await db.Set<Document>().SingleAsync(row => row.Id == copy);
        document.ReportedStatementsContent = pages;
        document.ReportedStatementsStatus = XbrlCaptureStatus.Captured;
        document.ReportedStatementsParseVersion = Document.ReportedStatementsParserVersion;
        document.ReportedStatementsParseAttemptVersion = Document.ReportedStatementsParserVersion;
        // What the parser stored before it knew owners: the parent's total under the subsidiary.
        db.Add(
            new ReportedFinancialStatement
            {
                DocumentId = copy,
                EquityIssuerId = subsidiary,
                AccessionNumber = Accession,
                Form = DocumentType.TenQ,
                RoleUri = "before-ownership",
                Kind = ReportedStatementKind.BalanceSheet,
                Payload = """{"Rows":[{"Concept":"Assets","Values":[41683]}]}""",
            }
        );
        await db.SaveChangesAsync();
        return (subsidiary, copy);
    }

    private Task SpendAttempts(Guid copy) =>
        SetAttempts(
            copy,
            XbrlFactExtractionService.RegistrantReplayVersion - 1,
            Document.MaxXbrlFactsAttempts,
            XbrlFactExtractionService.RegistrantReplayVersion - 1
        );

    // The balance sheet as EDGAR renders a combined one: the parent's rows first, the subsidiary's under its heading.
    private static byte[] StatementPages()
    {
        static string Row(string reference, string label, string cells) =>
            $"""
                <td class="pl"><a onclick="Show.showAR( this, 'defref_{reference}', window );">{label}</a></td>{cells}
                """;
        return ReportedStatementsBundle
            .Pack(
                new Dictionary<string, string>
                {
                    ["FilingSummary.xml"] = """
                    <FilingSummary><MyReports><Report>
                      <MenuCategory>Statements</MenuCategory><Position>4</Position>
                      <HtmlFileName>R4.htm</HtmlFileName><ShortName>Consolidated Balance Sheets</ShortName>
                    </Report></MyReports></FilingSummary>
                    """,
                    [
                        "R4.htm"
                    ] = $"""
                        <table class="report">
                          <tr><th class="tl">Consolidated Balance Sheets - USD ($) $ in Millions</th>
                            <th class="th">Sep. 30, 2026</th></tr>
                          <tr class="re">{Row(
                            "us-gaap_Assets",
                            "Total assets",
                            "<td class=\"nump\">41,683</td>"
                        )}</tr>
                          <tr class="rh">{Row(
                            "dei_LegalEntityAxis=" + OwnMember.Replace(':', '_'),
                            "Consumers Energy Company",
                            ""
                        )}</tr>
                          <tr class="re">{Row(
                            "us-gaap_Assets",
                            "Total assets",
                            "<td class=\"nump\">39,204</td>"
                        )}</tr>
                        </table>
                        """,
                }
            )
            .Compressed;
    }

    private async Task AssertReadOnce(Guid copy)
    {
        var document = await CurrentDocument(copy);
        (document.XbrlFactsVersion, document.XbrlFactsAttempts, document.XbrlFactsAttemptVersion)
            .Should()
            .Be(
                (
                    XbrlFactExtractionService.CurrentVersion,
                    0,
                    XbrlFactExtractionService.CurrentVersion
                )
            );
    }

    private async Task AssertOwnFiguresOnly(Guid subsidiary, Guid copy)
    {
        await AssertReadOnce(copy);
        (await Assets(subsidiary)).Should().Equal((OwnAssets, FinancialFactSource.FilingXbrl));

        var document = await CurrentDocument(copy);
        await using var db = fixture.CreateDbContext();
        var owner = await new ReportedFinancialStatementRepository(db)
            .GetOwnership(document)
            .SingleAsync();
        (owner.Role, owner.Member).Should().Be((FilingRegistrantRole.CoRegistrant, OwnMember));
        document.ReportedStatementsOwnershipKey.Should().NotBeNull().And.Be(owner.Key);
        document.ReportedStatementsParseAttempts.Should().Be(0);

        var statement = (await ReadableStatements()).Should().ContainSingle().Subject;
        statement.OwnershipKey.Should().Be(owner.Key);
        (statement.FiscalYear, statement.FiscalPeriod).Should().Be((2026, SecFiscalPeriod.Q3));
        JsonSerializer
            .Deserialize<ReportedStatementPayload>(statement.Payload)
            .Rows.Where(row => row.Concept == "Assets")
            .SelectMany(row => row.Values)
            .Should()
            .Equal(OwnAssetsInMillions);
    }

    private async Task<Document> CurrentDocument(Guid documentId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Set<Document>().AsNoTracking().SingleAsync(row => row.Id == documentId);
    }

    private async Task<List<ReportedFinancialStatement>> ReadableStatements()
    {
        await using var db = fixture.CreateDbContext();
        return await new ReportedFinancialStatementRepository(db)
            .GetAll()
            .AsNoTracking()
            .ToListAsync();
    }

    // The worker as it runs: a scope of its own for the batch and for each filing.
    private async Task Parse(Func<Task> onOpen = null)
    {
        var files = Substitute.For<IFileManager>();
        files.GetContent(Arg.Any<File>()).Returns(call => Read(call.Arg<File>()));
        files
            .OpenRead(Arg.Any<File>())
            .Returns<Task<Stream>>(async call => new MemoryStream(
                await Read(call.Arg<File>()),
                writable: false
            ));
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes
            .CreateScope()
            .Returns(_ =>
            {
                var db = fixture.CreateDbContext();
                _contexts.Add(db);
                var statements = new ReportedFinancialStatementRepository(db);
                return ServiceScopeSubstitute
                    .Create(
                        (typeof(EquiblesFinancialDbContext), db),
                        (typeof(DocumentRepository), new DocumentRepository(db)),
                        (typeof(ReportedFinancialStatementRepository), statements),
                        (
                            typeof(ReportedStatementKindSweep),
                            new ReportedStatementKindSweep(statements)
                        ),
                        (
                            typeof(ReportedStatementsParseService),
                            new ReportedStatementsParseService(statements, files)
                        )
                    )
                    .CreateScope();
            });
        await new StatementParser(scopes).Run();

        async Task<byte[]> Read(File file)
        {
            var bytes = file.FileContent.Bytes;
            if (onOpen != null)
                await onOpen();
            return bytes;
        }
    }

    private sealed class StatementParser(IServiceScopeFactory scopes)
        : ReportedStatementsParseWorker(
            Substitute.For<ILogger<ReportedStatementsParseWorker>>(),
            scopes,
            new ErrorReporter(scopes, Substitute.For<ILogger<ErrorReporter>>()),
            Options.Create(new ReportedStatementsParseOptions())
        )
    {
        public Task Run() => DoWork(CancellationToken.None);
    }
}
