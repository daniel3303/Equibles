using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.InsiderTrading;

// Older pairing let a Form 4/A claim the Form 4 filed two days after it and delete that filing's
// sales. Each reprocess cycle drops both filings' rows, so the filing sync reads them again.
[Collection(ParadeDbCollection.Name)]
public class InsiderFilingReprocessManagerLaterFiledClaimTests : ParadeDbMcpTestBase
{
    public InsiderFilingReprocessManagerLaterFiledClaimTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Run_AmendmentClaimingALaterFiledForm_DropsBothFilingsForReingest()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CLM", Cik: "0001842731");
        var owner = new InsiderOwner
        {
            Id = Guid.NewGuid(),
            OwnerCik = "0001910424",
            Name = "Owner",
        };
        InsiderTransaction Row(
            string accession,
            DateOnly filed,
            TransactionCode code = TransactionCode.Sale,
            int order = 0,
            string supersedes = null
        ) =>
            new()
            {
                Id = Guid.NewGuid(),
                EquityIssuerId = issuer.Id,
                InsiderOwnerId = owner.Id,
                AccessionNumber = accession,
                TransactionOrder = order,
                FilingDate = filed,
                TransactionDate = filed.AddDays(-2),
                TransactionCode = code,
                Shares = 100,
                SecurityTitle = "Common Stock",
                OwnershipNature = OwnershipNature.Direct,
                IsAmendment = supersedes != null,
                SupersededAccessionNumber = supersedes,
                ParserVersion = InsiderTransaction.CurrentParserVersion,
            };
        var rows = new Dictionary<string, InsiderTransaction>
        {
            // A 4/A filed 2026-09-16 that claimed the Form 4 filed two days after it.
            ["wrongClaim"] = Row(
                "0001976408-26-000852",
                new DateOnly(2026, 9, 16),
                supersedes: "0001976408-26-000856"
            ),
            ["laterMarker"] = Row(
                "0001976408-26-000856",
                new DateOnly(2026, 9, 18),
                TransactionCode.IngestMarker
            ),
            ["laterLeftover"] = Row("0001976408-26-000856", new DateOnly(2026, 9, 18), order: 1),
            // A 4/A that superseded the original filed before it stays as it is.
            ["rightClaim"] = Row(
                "0001976408-24-000200",
                new DateOnly(2024, 4, 2),
                supersedes: "0001976408-24-000100"
            ),
            ["earlierMarker"] = Row(
                "0001976408-24-000100",
                new DateOnly(2024, 3, 16),
                TransactionCode.IngestMarker
            ),
            ["unrelated"] = Row("0001976408-25-000300", new DateOnly(2025, 5, 5)),
        };
        DbContext.Add(issuer);
        DbContext.Add(owner);
        DbContext.AddRange(rows.Values);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using (var runContext = Fixture.CreateDbContext())
            await NewManager(runContext).Run();

        await using var verify = Fixture.CreateDbContext();
        var stored = await verify
            .Set<InsiderTransaction>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToDictionaryAsync(row => row.Id);
        stored
            .Keys.Should()
            .BeEquivalentTo(
                new[] { "rightClaim", "earlierMarker", "unrelated" }.Select(key => rows[key].Id),
                "the filing sync reads the amendment and the later Form again, and pairs the amendment under the filed-no-later guard"
            );
        stored[rows["rightClaim"].Id].SupersededAccessionNumber.Should().Be("0001976408-24-000100");

        await using (var rerunContext = Fixture.CreateDbContext())
            await NewManager(rerunContext).Run();
        await using var reverify = Fixture.CreateDbContext();
        (await reverify.Set<InsiderTransaction>().IgnoreQueryFilters().CountAsync())
            .Should()
            .Be(3, "a cycle with no such claim changes nothing");
    }

    private static InsiderFilingReprocessManager NewManager(
        Equibles.Data.EquiblesFinancialDbContext context
    ) =>
        new(
            new InsiderTransactionRepository(context),
            new InsiderFilingRepository(context),
            new EquityDailyStockPriceRepository(context),
            new StockSplitRepository(context),
            new EquityIssuerRepository(context),
            new InsiderTransactionPriceValidator(),
            Substitute.For<ISecEdgarClient>(),
            Substitute.For<IFileManager>(),
            context,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<InsiderFilingReprocessManager>>()
        );
}
