using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

// How a company names its fiscal year is read on every facts sync from the fiscal year SEC
// records for each annual report, and stored beside the year end. Stored fiscal years keep the
// calendar year the period ends in; only the label a reader sees follows the company.
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsImportFiscalYearNamingTests : IAsyncLifetime
{
    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];

    public FinancialFactsImportFiscalYearNamingTests(ParadeDbFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var ctx in _contexts)
            ctx.Dispose();
        return Task.CompletedTask;
    }

    private IServiceScopeFactory CreateScopeFactory(DbCommandInterceptor interceptor)
    {
        var sharesProvider = Substitute.For<ISharesOutstandingProvider>();
        sharesProvider
            .GetCurrentSharesOutstanding(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<long?>(null));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var ctx =
                    interceptor == null
                        ? _fixture.CreateDbContext()
                        : _fixture.CreateDbContext(options => options.AddInterceptors(interceptor));
                _contexts.Add(ctx);
                var sp = Substitute.For<IServiceProvider>();
                sp.GetService(typeof(EquiblesFinancialDbContext)).Returns(ctx);
                sp.GetService(typeof(FinancialConceptRepository))
                    .Returns(new FinancialConceptRepository(ctx));
                sp.GetService(typeof(FinancialFactsSyncStatusRepository))
                    .Returns(new FinancialFactsSyncStatusRepository(ctx));
                sp.GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(ctx));
                sp.GetService(typeof(DocumentRepository)).Returns(new DocumentRepository(ctx));
                sp.GetService(typeof(ISharesOutstandingProvider)).Returns(sharesProvider);
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(sp);
                return scope;
            });
        return scopeFactory;
    }

    private async Task<EquityIssuer> SeedRetailer(
        int? storedNaming = null,
        FiscalYearNamingSource? source = null,
        int? filing = null,
        int? majority = null,
        bool hasRecordedYearEnd = true
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "HD",
            Name: "The Home Depot, Inc.",
            Cik: "0000354950",
            FiscalYearEndMonth: hasRecordedYearEnd ? 1 : null,
            FiscalYearEndDay: hasRecordedYearEnd ? 31 : null
        );
        stock.FiscalYearLabelOffset = storedNaming;
        stock.FiscalYearLabelOffsetSource = source;
        stock.FilingFiscalYearLabelOffset = filing;
        stock.FilingMajorityFiscalYearLabelOffset = majority;
        await using var seed = _fixture.CreateDbContext();
        seed.Set<EquityIssuer>().Add(stock);
        await seed.SaveChangesAsync(CancellationToken.None);
        return stock;
    }

    // One annual report as Company Facts serves it: its own year and two comparatives, every
    // value under the filing's fiscal year.
    private static IEnumerable<CompanyFactValue> AnnualReport(
        string accession,
        int secFiscalYear,
        DateOnly filed,
        params (DateOnly Start, DateOnly End)[] years
    ) =>
        years.Select(
            (year, index) =>
                new CompanyFactValue
                {
                    Start = year.Start,
                    End = year.End,
                    Val = 150_000_000_000m + index,
                    Accn = accession,
                    Fy = secFiscalYear,
                    Fp = "FY",
                    Form = "10-K",
                    Filed = filed,
                }
        );

    private static readonly (DateOnly Start, DateOnly End) Year2025 = (
        new DateOnly(2025, 2, 3),
        new DateOnly(2026, 2, 1)
    );
    private static readonly (DateOnly Start, DateOnly End) Year2024 = (
        new DateOnly(2024, 1, 29),
        new DateOnly(2025, 2, 2)
    );
    private static readonly (DateOnly Start, DateOnly End) Year2023 = (
        new DateOnly(2023, 1, 30),
        new DateOnly(2024, 1, 28)
    );

    private FinancialFactsImportService Importer(params CompanyFactValue[] values) =>
        Importer(values, null);

    private FinancialFactsImportService Importer(
        CompanyFactValue[] values,
        DbCommandInterceptor interceptor
    )
    {
        var secEdgarClient = Substitute.For<ISecEdgarClient>();
        secEdgarClient
            .GetCompanyFacts("0000354950")
            .Returns(
                new CompanyFactsResponse
                {
                    Cik = 354950,
                    EntityName = "The Home Depot, Inc.",
                    Facts = new()
                    {
                        ["us-gaap"] = new()
                        {
                            ["Revenues"] = new CompanyFactConcept
                            {
                                Label = "Revenues",
                                Units = new() { ["USD"] = values.ToList() },
                            },
                        },
                    },
                }
            );
        return new FinancialFactsImportService(
            CreateScopeFactory(interceptor),
            secEdgarClient,
            Substitute.For<ILogger<FinancialFactsImportService>>(),
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            )
        );
    }

    private async Task<int?> StoredNaming(Guid issuerId)
    {
        await using var verify = _fixture.CreateDbContext();
        return await verify
            .Set<EquityIssuer>()
            .Where(issuer => issuer.Id == issuerId)
            .Select(issuer => issuer.FiscalYearLabelOffset)
            .SingleAsync(CancellationToken.None);
    }

    private sealed record Naming(
        int? Offset,
        FiscalYearNamingSource? Source,
        int? Filing,
        int? Majority
    );

    private static Naming NamingOf(EquityIssuer issuer) =>
        new(
            issuer.FiscalYearLabelOffset,
            issuer.FiscalYearLabelOffsetSource,
            issuer.FilingFiscalYearLabelOffset,
            issuer.FilingMajorityFiscalYearLabelOffset
        );

    private async Task<Naming> StoredRecord(Guid issuerId)
    {
        await using var verify = _fixture.CreateDbContext();
        return NamingOf(
            await verify
                .Set<EquityIssuer>()
                .SingleAsync(issuer => issuer.Id == issuerId, CancellationToken.None)
        );
    }

    // One annual report a year, newest first from the year ended January 2026, each off the year it
    // is stored under by the given offset.
    private static CompanyFactValue[] ReportsOffBy(params int[] offsets) =>
        offsets
            .SelectMany(
                (offset, index) =>
                    AnnualReport(
                        $"0000354950-{26 - index:00}-000085",
                        2026 - index + offset,
                        new DateOnly(2026 - index, 3, 21),
                        (new DateOnly(2025 - index, 2, 1), new DateOnly(2026 - index, 1, 31))
                    )
            )
            .ToArray();

    private static CompanyFactValue[] TwoReportsNamedForTheStartYear() =>
        [
            .. AnnualReport(
                "0001628280-26-019436",
                2025,
                new DateOnly(2026, 3, 18),
                Year2025,
                Year2024,
                Year2023
            ),
            .. AnnualReport(
                "0000354950-25-000085",
                2024,
                new DateOnly(2025, 3, 21),
                Year2024,
                Year2023
            ),
        ];

    [Fact]
    public async Task Import_ReportsNamedForTheYearTheyStartIn_StoresTheNamingAndKeepsStoredYears()
    {
        var stock = await SeedRetailer();

        await Importer(TwoReportsNamedForTheStartYear()).Import(stock, CancellationToken.None);

        var expected = new Naming(-1, FiscalYearNamingSource.AnnualReports, -1, null);
        (await StoredRecord(stock.Id)).Should().Be(expected);
        NamingOf(stock).Should().Be(expected);
        await using var verify = _fixture.CreateDbContext();
        var years = await verify
            .Set<FinancialFact>()
            .Where(fact => fact.EquityIssuerId == stock.Id)
            .Select(fact => new { fact.PeriodEnd, fact.FiscalYear })
            .Distinct()
            .OrderByDescending(fact => fact.PeriodEnd)
            .ToListAsync(CancellationToken.None);
        // The comparatives carry the filing's year on the wire and are no evidence: each stored
        // year is still the calendar year its period ends in.
        years.Select(year => year.FiscalYear).Should().Equal(2026, 2025, 2024);
    }

    // A 10-K that also tags next year's span (a schedule ending after the filing date) must not
    // read that span as the report's own year: the end-year filer would read one year low.
    [Fact]
    public async Task Import_ReportTaggingNextYearsSpan_ReadsItsOwnYear()
    {
        var stock = await SeedRetailer();
        var nextYear = (Start: new DateOnly(2026, 2, 2), End: new DateOnly(2027, 1, 31));
        var importer = Importer([
            .. AnnualReport(
                "0001045810-26-000021",
                2026,
                new DateOnly(2026, 3, 18),
                nextYear,
                Year2025,
                Year2024
            ),
        ]);

        await importer.Import(stock, CancellationToken.None);

        (await StoredNaming(stock.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Import_NothingNewFiled_StillStoresTheNaming()
    {
        var stock = await SeedRetailer();
        await Importer(TwoReportsNamedForTheStartYear()).Import(stock, CancellationToken.None);
        await using (var reset = _fixture.CreateDbContext())
        {
            await reset
                .Set<EquityIssuer>()
                .Where(issuer => issuer.Id == stock.Id)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(issuer => issuer.FiscalYearLabelOffset, (int?)null)
                );
        }
        stock.FiscalYearLabelOffset = null;

        await Importer(TwoReportsNamedForTheStartYear()).Import(stock, CancellationToken.None);

        (await StoredNaming(stock.Id)).Should().Be(-1);
    }

    [Fact]
    public async Task Import_PayloadWithoutAnAnnualReport_LeavesTheStoredNaming()
    {
        var stock = await SeedRetailer(-1, FiscalYearNamingSource.AnnualReports, -1, 0);
        var quarter = new CompanyFactValue
        {
            Start = new DateOnly(2026, 2, 2),
            End = new DateOnly(2026, 5, 3),
            Val = 39_000_000_000m,
            Accn = "0000354950-26-000140",
            Fy = 2026,
            Fp = "Q1",
            Form = "10-Q",
            Filed = new DateOnly(2026, 5, 20),
        };

        await Importer(quarter).Import(stock, CancellationToken.None);

        (await StoredRecord(stock.Id))
            .Should()
            .Be(new Naming(-1, FiscalYearNamingSource.AnnualReports, -1, 0));
    }

    [Theory]
    // Stored before the source was recorded: only the annual reports settled those.
    [InlineData(null)]
    [InlineData(FiscalYearNamingSource.AnnualReports)]
    public async Task Import_ReportsThatDisagree_ClearTheStoredNaming(
        FiscalYearNamingSource? source
    )
    {
        var stock = await SeedRetailer(-1, source, filing: -1);
        CompanyFactValue[] values =
        [
            // The newest report carries the calendar year it ends in, the one before it the
            // year it starts in: one of them is mistyped, so neither settles the naming.
            .. AnnualReport("0001628280-26-019436", 2026, new DateOnly(2026, 3, 18), Year2025),
            .. AnnualReport("0000354950-25-000085", 2024, new DateOnly(2025, 3, 21), Year2024),
        ];

        await Importer(values).Import(stock, CancellationToken.None);

        (await StoredRecord(stock.Id))
            .Should()
            .Be(new Naming(null, FiscalYearNamingSource.AnnualReports, null, null));
    }

    [Fact]
    public async Task Import_MostOfSevenReportsAgree_StoresTheMajorityBesideTheUnsettledNaming()
    {
        var stock = await SeedRetailer();

        await Importer(ReportsOffBy(-1, -1, 0, -1, -1, -1, -1))
            .Import(stock, CancellationToken.None);

        var expected = new Naming(null, FiscalYearNamingSource.AnnualReports, null, -1);
        (await StoredRecord(stock.Id)).Should().Be(expected);
        NamingOf(stock).Should().Be(expected);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(-1, -1)]
    public async Task Import_RecoveredYearEnd_RefreshesSevenReportNamingWithoutNewFilings(
        int thirdReportOffset,
        int? expectedStrict
    )
    {
        var stock = await SeedRetailer(hasRecordedYearEnd: false);
        var original = ReportsOffBy(0, 0, 0, 0, 0, 0, 0);
        await Importer(original).Import(stock, CancellationToken.None);

        var changedAt = stock.FiscalYearEndMonthChangedAt;
        changedAt.Should().NotBeNull();
        stock.FiscalYearEndFromReports.Should().BeTrue();
        (stock.FiscalYearEndMonth, stock.FiscalYearEndDay).Should().Be((1, 31));
        NamingOf(stock).Should().Be(new Naming(0, FiscalYearNamingSource.AnnualReports, 0, 0));

        var mistyped = ReportsOffBy(-1, -1, thirdReportOffset, -1, -1, -1, -1);
        mistyped[0].Val += 1_000_000m;
        var importer = Importer(mistyped);
        await importer.Import(stock, CancellationToken.None);

        var expected = new Naming(0, FiscalYearNamingSource.AnnualReports, expectedStrict, -1);
        (await StoredRecord(stock.Id)).Should().Be(expected);
        NamingOf(stock).Should().Be(expected);
        stock.FiscalYearEndMonthChangedAt.Should().Be(changedAt);

        // A changed value under the same filing proves the ordinary import still skipped rewriting facts.
        await using var verify = _fixture.CreateDbContext();
        var facts = await verify
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(fact => fact.EquityIssuerId == stock.Id)
            .ToListAsync();
        facts
            .Should()
            .HaveCount(7)
            .And.OnlyContain(fact =>
                fact.Value == original[0].Val && fact.FiscalYear == fact.PeriodEnd.Year
            );

        int namingWrites = 0;
        var countWrites = new BeforeNamingWrite(_ =>
        {
            namingWrites++;
            return Task.CompletedTask;
        });
        await Importer(mistyped, countWrites).Import(stock, CancellationToken.None);
        namingWrites.Should().Be(0);
        (await StoredRecord(stock.Id)).Should().Be(expected);
        stock.FiscalYearEndMonthChangedAt.Should().Be(changedAt);
    }

    // The newest three reports contradict each other, which clears a naming they settled themselves;
    // one the company's own disclosures settled stands, a voided one included, and what the reports
    // say is still kept beside it.
    [Theory]
    [InlineData(-1)]
    [InlineData(null)]
    public async Task Import_NamingSettledByCompanyDisclosures_StandsAndKeepsWhatTheReportsSay(
        int? settled
    )
    {
        var source = FiscalYearNamingSource.CompanyDisclosures;
        var stock = await SeedRetailer(settled, source, filing: 0);

        await Importer(ReportsOffBy(-1, -1, 0, -1, -1, -1, -1))
            .Import(stock, CancellationToken.None);

        var expected = new Naming(settled, source, null, -1);
        (await StoredRecord(stock.Id)).Should().Be(expected);
        NamingOf(stock).Should().Be(expected);
    }

    // The source is judged on the stored row, never on the company as the cycle loaded it.
    [Fact]
    public async Task Import_NamingSettledByCompanyDisclosuresAfterTheCompanyWasLoaded_Stands()
    {
        var stock = await SeedRetailer();
        await using (var host = _fixture.CreateDbContext())
        {
            await host.Set<EquityIssuer>()
                .Where(issuer => issuer.Id == stock.Id)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(issuer => issuer.FiscalYearLabelOffset, 0)
                        .SetProperty(
                            issuer => issuer.FiscalYearLabelOffsetSource,
                            FiscalYearNamingSource.CompanyDisclosures
                        )
                );
        }

        await Importer(TwoReportsNamedForTheStartYear()).Import(stock, CancellationToken.None);

        var expected = new Naming(0, FiscalYearNamingSource.CompanyDisclosures, -1, null);
        (await StoredRecord(stock.Id)).Should().Be(expected);
        NamingOf(stock).Should().Be(expected);
    }

    [Fact]
    public async Task Import_ReportsThatNeverSettledAnything_StampNoSource()
    {
        var stock = await SeedRetailer();

        await Importer(ReportsOffBy(-1, 0)).Import(stock, CancellationToken.None);

        (await StoredRecord(stock.Id)).Should().Be(new Naming(null, null, null, null));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(null, true)]
    public async Task Import_CompanyDisclosuresCommittedDuringTheNamingWrite_TakePrecedence(
        int? disclosure,
        bool recoverYearEnd
    )
    {
        var stock = await SeedRetailer(hasRecordedYearEnd: !recoverYearEnd);
        var settleBeforeWrite = new BeforeNamingWrite(async token =>
        {
            await using var host = _fixture.CreateDbContext();
            await host.Set<EquityIssuer>()
                .Where(issuer => issuer.Id == stock.Id)
                .ExecuteUpdateAsync(
                    set =>
                        set.SetProperty(issuer => issuer.FiscalYearLabelOffset, disclosure)
                            .SetProperty(
                                issuer => issuer.FiscalYearLabelOffsetSource,
                                FiscalYearNamingSource.CompanyDisclosures
                            ),
                    token
                );
        });

        var reports = recoverYearEnd ? ReportsOffBy(0, 0, 0) : TwoReportsNamedForTheStartYear();
        await Importer(reports, settleBeforeWrite).Import(stock, CancellationToken.None);

        var expected = new Naming(
            disclosure,
            FiscalYearNamingSource.CompanyDisclosures,
            recoverYearEnd ? 0 : -1,
            null
        );
        stock.FiscalYearEndFromReports.Should().Be(recoverYearEnd);
        (await StoredRecord(stock.Id)).Should().Be(expected);
        NamingOf(stock).Should().Be(expected);
    }

    private sealed class BeforeNamingWrite(Func<CancellationToken, Task> settle)
        : DbCommandInterceptor
    {
        // A tracked save reads a result for the affected row; a bulk update does not.
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            await SettleBeforeNamingUpdate(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await SettleBeforeNamingUpdate(command, cancellationToken);
            return result;
        }

        private Task SettleBeforeNamingUpdate(DbCommand command, CancellationToken token) =>
            command.CommandText.StartsWith("UPDATE \"EquityIssuer\"", StringComparison.Ordinal)
            && command.CommandText.Contains(
                "\"FilingFiscalYearLabelOffset\"",
                StringComparison.Ordinal
            )
                ? settle(token)
                : Task.CompletedTask;
    }
}
