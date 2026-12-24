using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using MediaFile = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class ReportedStatementOwnershipTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CurrentStatements_UseFilingSpecificEvidenceAndReopenOnlyWhenItsBasisChanges(
        bool secondCopy
    )
    {
        const string accession = "0000000001-26-000001";
        var firstIssuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "FIRST", Cik: "1");
        var secondIssuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SECOND", Cik: "2");
        var local = new MediaFile
        {
            StorageProvider = StorageProvider.FileSystem,
            RelativePath = "xbrl/local.gz",
        };
        Document MakeDocument(Guid issuer, string filing) =>
            new()
            {
                EquityIssuerId = issuer,
                Content = local,
                XbrlContent = local,
                ReportedStatementsContent = local,
                AccessionNumber = filing,
                DocumentType = DocumentType.TenQ,
                ReportedStatementsStatus = XbrlCaptureStatus.Captured,
                ReportedStatementsParseVersion = Document.ReportedStatementsParserVersion,
                ReportedStatementsParseAttemptVersion = Document.ReportedStatementsParserVersion,
            };
        var shared = MakeDocument(firstIssuer.Id, accession);
        var ordinary = MakeDocument(firstIssuer.Id, "0000000001-26-000002");
        ReportedFinancialStatement Statement(Document document) =>
            new()
            {
                Document = document,
                EquityIssuerId = document.EquityIssuerId,
                AccessionNumber = document.AccessionNumber,
                Form = document.DocumentType,
                RoleUri = "balance",
                Kind = ReportedStatementKind.BalanceSheet,
                Payload = "{}",
            };
        var sharedStatement = Statement(shared);
        DbContext.AddRange(firstIssuer, secondIssuer, sharedStatement, Statement(ordinary));
        await DbContext.SaveChangesAsync();

        var statements = new ReportedFinancialStatementRepository(DbContext);
        var facts = new FinancialFactRepository(DbContext);
        var ownership = statements.GetOwnership(DbContext.Set<Document>());
        IQueryable<Document> Due() => ReportedStatementsParseWorker.DueOwnership(ownership);
        Task<List<Guid>> Visible() =>
            statements.GetAll().Select(row => row.DocumentId).ToListAsync();
        (await Visible()).Should().BeEquivalentTo(new[] { shared.Id, ordinary.Id });

        if (secondCopy)
        {
            DbContext.Add(MakeDocument(secondIssuer.Id, accession));
        }
        else
        {
            DbContext.AddRange(
                new[] { "1", "2" }.Select(
                    (cik, ordinal) =>
                        new SecSubmissionParty
                        {
                            AccessionNumber = accession,
                            Cik = cik,
                            Role = SecSubmissionPartyRole.Filer,
                            BlockOrdinal = ordinal,
                            Form = "10-Q",
                            HeaderSource = accession,
                            EvidenceDigest = "digest",
                        }
                )
            );
        }
        await DbContext.SaveChangesAsync();
        (await Visible()).Should().Equal(ordinary.Id);
        (await facts.GetReportedStatements().Select(row => row.DocumentId).ToListAsync())
            .Should()
            .Equal(ordinary.Id);
        (await Due().Select(row => row.Id).ToListAsync()).Should().Contain(shared.Id);

        shared.ReportedStatementsOwnershipKey = ReportedStatementOwnership.AwaitingCover;
        // The second copy also waits for its own cover in the shared-accession case.
        if (secondCopy)
            (
                await DbContext
                    .Set<Document>()
                    .SingleAsync(row => row.EquityIssuerId == secondIssuer.Id)
            ).ReportedStatementsOwnershipKey = ReportedStatementOwnership.AwaitingCover;
        await DbContext.SaveChangesAsync();
        (await Due().ToListAsync()).Should().BeEmpty();

        var cover = new IssuerCoverStatement
        {
            DocumentId = shared.Id,
            EquityIssuerId = shared.EquityIssuerId,
            AccessionNumber = accession,
            Form = shared.DocumentType,
            RegistrantRole = FilingRegistrantRole.CoRegistrant,
            RegistrantMember = "filer:OwnMember",
        };
        DbContext.Add(cover);
        await DbContext.SaveChangesAsync();
        (await Due().Select(row => row.Id).ToListAsync()).Should().Equal(shared.Id);
        (await Visible()).Should().Equal(ordinary.Id);

        shared.ReportedStatementsOwnershipKey = await ownership
            .Where(state => state.Document.Id == shared.Id)
            .Select(state => state.Key)
            .SingleAsync();
        shared.ReportedStatementsParseAttempts = Document.MaxReportedStatementsParseAttempts;
        await DbContext.SaveChangesAsync();
        (await Due().ToListAsync()).Should().BeEmpty();
        (await Visible()).Should().Equal(ordinary.Id);

        shared.ReportedStatementsParseAttempts = 0;
        sharedStatement.OwnershipKey = shared.ReportedStatementsOwnershipKey;
        await DbContext.SaveChangesAsync();
        (await Due().ToListAsync()).Should().BeEmpty();
        (await Visible()).Should().BeEquivalentTo(new[] { shared.Id, ordinary.Id });

        sharedStatement.OwnershipKey = null;
        await DbContext.SaveChangesAsync();
        (await Visible()).Should().Equal(ordinary.Id);
        (await Due().Select(row => row.Id).ToListAsync()).Should().Equal(shared.Id);

        sharedStatement.OwnershipKey = shared.ReportedStatementsOwnershipKey;
        cover.RegistrantMember = "filer:CorrectedMember";
        await DbContext.SaveChangesAsync();
        (await Visible()).Should().Equal(ordinary.Id);
        (await Due().Select(row => row.Id).ToListAsync()).Should().Equal(shared.Id);
    }
}
