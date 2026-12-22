using Equibles.CommonStocks.Data;
using Equibles.Data;
using Equibles.Media.Data;
using Equibles.Sec.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Equibles.UnitTests.Sec;

public class ReportedStatementKindSweepTests
{
    private static readonly string[] BalanceSheetLines =
    [
        "Assets",
        "Liabilities",
        "StockholdersEquity",
        "LiabilitiesAndStockholdersEquity",
    ];

    [Fact]
    public async Task ClassifyNext_ReadsEveryOlderStatementOnceFromWhatIsStored()
    {
        await using var db = NewDb();
        var balanceSheet = Stored("Statements of Condition", BalanceSheetLines);
        var income = Stored(
            "Statements of Income",
            ["NetIncomeLoss"],
            ReportedStatementKind.Income
        );
        var unknown = Stored("Schedule of Investments", ["InvestmentOwnedAtFairValue"]);
        var current = Stored("Statements of Condition", BalanceSheetLines);
        current.KindVersion = ReportedStatementKindClassifier.CurrentVersion;
        db.AddRange(balanceSheet, income, unknown, current);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var sweep = new ReportedStatementKindSweep(new ReportedFinancialStatementRepository(db));

        var (classified, changed) = (0, 0);
        Guid? last = Guid.Empty;
        while (last is { } after)
        {
            (last, var read, var moved) = await sweep.ClassifyNext(
                after,
                2,
                CancellationToken.None
            );
            classified += read;
            changed += moved;
        }

        classified.Should().Be(3);
        changed.Should().Be(1);
        (await sweep.AnyDue(CancellationToken.None)).Should().BeFalse();
        db.ChangeTracker.Clear();
        var kinds = await db.Set<ReportedFinancialStatement>()
            .ToDictionaryAsync(statement => statement.Id, statement => statement.Kind);
        kinds[balanceSheet.Id].Should().Be(ReportedStatementKind.BalanceSheet);
        kinds[income.Id].Should().Be(ReportedStatementKind.Income);
        kinds[unknown.Id].Should().Be(ReportedStatementKind.Other);
        kinds[current.Id].Should().Be(ReportedStatementKind.Other);
    }

    private static EquiblesFinancialDbContext NewDb() =>
        new(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new MediaModuleConfiguration(),
                new SecModuleConfiguration(),
                new FinancialFactsModuleConfiguration(),
                new IgnoreVectors(),
            }
        );

    private static ReportedFinancialStatement Stored(
        string title,
        string[] lines,
        ReportedStatementKind kind = ReportedStatementKind.Other
    ) =>
        new()
        {
            EquityIssuerId = Guid.NewGuid(),
            DocumentId = Guid.NewGuid(),
            AccessionNumber = "0000000000-26-000001",
            RoleUri = title,
            RoleShortName = title,
            Form = DocumentType.TenK,
            Kind = kind,
            Payload = JsonConvert.SerializeObject(
                new ReportedStatementPayload
                {
                    Columns = [new ReportedStatementColumn { IsInstant = true }],
                    Rows = lines
                        .Select(line => new ReportedStatementRow
                        {
                            Taxonomy = "us-gaap",
                            Concept = line,
                        })
                        .ToList(),
                }
            ),
        };

    private sealed class IgnoreVectors : IFinancialModule
    {
        public void ConfigureEntities(ModelBuilder builder)
        {
            builder.Ignore<Chunk>();
            builder.Ignore<Embedding>();
        }
    }
}
