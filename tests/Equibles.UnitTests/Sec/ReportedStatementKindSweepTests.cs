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

    // The long title that named this statement is not stored, only the kind it gave.
    [Fact]
    public async Task ClassifyNext_KeepsTheKindOnlyTheLongTitleNamed()
    {
        await using var db = NewDb();
        var results = Stored(
            "Consolidated Results",
            ["Revenues", "NetIncomeLoss"],
            ReportedStatementKind.Income
        );
        db.Add(results);
        await db.SaveChangesAsync();

        await Sweep(db);

        (await db.Set<ReportedFinancialStatement>().SingleAsync())
            .Kind.Should()
            .Be(ReportedStatementKind.Income);
    }

    [Fact]
    public async Task ClassifyNext_FindsABalanceSheetWhoseTitleNamesNoStatement()
    {
        await using var db = NewDb();
        db.Add(Stored("Assets and Liabilities", ["Assets", "LiabilitiesAndStockholdersEquity"]));
        await db.SaveChangesAsync();

        await Sweep(db);

        (await db.Set<ReportedFinancialStatement>().SingleAsync())
            .Kind.Should()
            .Be(ReportedStatementKind.BalanceSheet);
    }

    [Theory]
    [InlineData("Supplemental Parent Company Statements of Condition")]
    [InlineData("Parent Company Only Balance Sheets")]
    [InlineData("Consolidated Balance Sheets - Variable Interest Entities")]
    public async Task ReadersOfTheCompanysStatement_NeverTakeOneOfPartOfTheCompany(string title)
    {
        await using var db = NewDb();
        var part = Stored(title, BalanceSheetLines);
        part.Position = 2;
        var whole = Stored(
            "Consolidated Balance Sheets",
            BalanceSheetLines,
            ReportedStatementKind.BalanceSheet
        );
        whole.Position = 4;
        whole.EquityIssuerId = part.EquityIssuerId;
        whole.DocumentId = part.DocumentId;
        db.AddRange(part, whole);
        await db.SaveChangesAsync();
        var statements = new ReportedFinancialStatementRepository(db);

        await Sweep(db);

        (
            await statements
                .GetPrimaryByPeriodEnd(
                    part.EquityIssuerId,
                    ReportedStatementKind.BalanceSheet,
                    part.PrimaryPeriodEnd
                )
                .Select(statement => statement.RoleShortName)
                .ToListAsync()
        )
            .Should()
            .Equal(whole.RoleShortName);
    }

    // A pro forma filed after the annual report, and a parent's income statement beside a group
    // that states its profit and comprehensive income in one statement.
    [Fact]
    public async Task OfTheCompany_PrefersTheWholeCompanyAcrossFilingsAndProfitStatements()
    {
        await using var db = NewDb();
        var whole = Whole("Balance Sheets", ReportedStatementKind.BalanceSheet);
        var proForma = Part("Pro Forma Balance Sheet", ReportedStatementKind.BalanceSheet);
        var profit = Whole(
            "Statements of Comprehensive Income",
            ReportedStatementKind.ComprehensiveIncome
        );
        var parentProfit = Part("Parent Company Income", ReportedStatementKind.Income);
        var alone = Part("Supplemental Cash Flows", ReportedStatementKind.CashFlow);
        db.AddRange(whole, proForma, profit, parentProfit, alone);
        await db.SaveChangesAsync();

        (
            await new ReportedFinancialStatementRepository(db)
                .GetOfTheCompany()
                .Select(statement => statement.RoleShortName)
                .ToListAsync()
        )
            .Should()
            .BeEquivalentTo(whole.RoleShortName, profit.RoleShortName, alone.RoleShortName);
    }

    // The in-memory provider also runs shapes PostgreSQL has no translation for.
    [Fact]
    public void GetPrimaryByPeriodEnd_TranslatesForPostgres()
    {
        using var db = NewDb(options =>
            options.UseNpgsql("Host=localhost;Database=translation-only")
        );
        var date = new DateOnly(2026, 6, 30);

        new ReportedFinancialStatementRepository(db)
            .GetPrimaryByPeriodEnd(Issuer, ReportedStatementKind.BalanceSheet, date, date)
            .ToQueryString()
            .Should()
            .Contain("IsLimitedScope");
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("{broken", false)]
    [InlineData("{\"Rows\":[null,{}, {\"PresentationContext\":null}]}", false)]
    [InlineData("""{"Rows":[{"PresentationContext":"\uD800"}]}""", false)]
    [InlineData(
        "{\"Rows\":[{\"PresentationContext\":[\"defref_dei_LegalEntityAxis=member\"]}]}",
        false
    )]
    [InlineData(
        "{\"Rows\":[{}, {\"PresentationContext\":\"defref_dei_LegalEntityAxis=member\"}]}",
        true
    )]
    public async Task HasTrackedOwnership_RequiresAStructuredLegacyHeading(
        string payload,
        bool expected
    )
    {
        await using var db = NewDb();
        var document = new Document
        {
            EquityIssuerId = Issuer,
            DocumentType = DocumentType.TenQ,
            AccessionNumber = "0000000000-26-000001",
        };
        var statement = Whole("balance", ReportedStatementKind.BalanceSheet);
        statement.DocumentId = document.Id;
        statement.Payload = payload;
        db.AddRange(document, statement);
        await db.SaveChangesAsync();

        var repository = new ReportedFinancialStatementRepository(db);
        (await repository.HasTrackedOwnership(Issuer, CancellationToken.None))
            .Should()
            .Be(expected);
    }

    private static readonly Guid Issuer = Guid.NewGuid();

    private static ReportedFinancialStatement Whole(string title, ReportedStatementKind kind)
    {
        var statement = Stored(title, ["Assets"], kind);
        statement.EquityIssuerId = Issuer;
        return statement;
    }

    private static ReportedFinancialStatement Part(string title, ReportedStatementKind kind)
    {
        var statement = Whole(title, kind);
        statement.IsLimitedScope = true;
        return statement;
    }

    private static async Task Sweep(EquiblesFinancialDbContext db)
    {
        var sweep = new ReportedStatementKindSweep(new ReportedFinancialStatementRepository(db));
        await sweep.ClassifyNext(Guid.Empty, 10, CancellationToken.None);
        db.ChangeTracker.Clear();
    }

    private static EquiblesFinancialDbContext NewDb() =>
        NewDb(options => options.UseInMemoryDatabase(Guid.NewGuid().ToString()));

    private static EquiblesFinancialDbContext NewDb(
        Action<DbContextOptionsBuilder<EquiblesFinancialDbContext>> provider
    )
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>();
        provider(options);
        return new(
            options.Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new MediaModuleConfiguration(),
                new SecModuleConfiguration(),
                new FinancialFactsModuleConfiguration(),
                new IgnoreVectors(),
            }
        );
    }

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
