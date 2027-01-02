using System.Text;
using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ClearExtensions;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The release check end to end on Xponential's release for 2023, a year its next report restates: found by
/// the sweep, looked up in the stored release, and applied by the fact and the statement tool alike.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ReleaseStatedRevenueLaneTests : ReleaseStatedRevenueTestBase
{
    public ReleaseStatedRevenueLaneTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // The release prints equipment revenue beside the total, so the figure a tag of equipment revenue
    // leaves stands in the release and is still not the company's revenue.
    [Theory]
    [InlineData(318_660, 228_465, "$90,195,000", true)]
    [InlineData(56_454, 40_086, "$16,368,000", false)]
    public async Task LookUp_TheReleaseStatesTheTotal_ShowsOnlyAQuarterOfThatTotal(
        int year,
        int threeQuarters,
        string quarter,
        bool shown
    )
    {
        var stock = await SeedRestatedYear(year, threeQuarters);
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);
        (await Facts(true).GetFinancialFact("XPOF", "revenue")).Should().NotContain(quarter);

        (await LookUp(stock)).Should().Be(1);

        foreach (var showsUnchecked in new[] { false, true })
        {
            var facts = await Facts(true, showsUnchecked).GetFinancialFact("XPOF", "revenue");
            facts.Contains($"{quarter} (derived, as first filed)").Should().Be(shown);
            facts.Contains("| 2023 | Q4 |").Should().Be(shown);
            (await Income(true, showsUnchecked)).Contains(quarter).Should().Be(shown);
        }
        (await Facts(false).GetFinancialFact("XPOF", "revenue")).Should().NotContain(quarter);
        (await Income(false)).Should().NotContain(quarter);
    }

    [Fact]
    public async Task LookUp_NoReleaseStatesTheQuarter_ShowsItOnlyWhereUncheckedQuartersAreShown()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        await SeedRelease(stock, "The company announced a quarterly dividend.");
        (await Income(true, showsUnchecked: true)).Should().NotContain("$90,195,000");

        (await LookUp(stock)).Should().Be(1);

        (await Income(true, showsUnchecked: true)).Should().Contain("$90,195,000");
        (await Income(true)).Should().NotContain("$90,195,000");
        (await Stated())
            .Should()
            .BeEquivalentTo(new { Quarter = (decimal?)null, DocumentId = (Guid?)null });
    }

    // One tag states the year alike throughout, so the tool works the quarter out without the option too. The
    // other tag's year moved in the 2025 report and moved back in the 2026 one.
    [Theory]
    [InlineData(318_660, 228_465, "$90,195,000", true)]
    [InlineData(56_454, 40_086, "$16,368,000", false)]
    public async Task GetFinancialFact_TheQuarterIsShownAtTheSameFigureAnyway_OnlyAnAgreeingReleaseLabelsIt(
        int year,
        int threeQuarters,
        string quarter,
        bool labelledOnceLookedUp
    )
    {
        var stock = await SeedRestatedYear(year, threeQuarters, Sales);
        AddYear(stock, 2023, year, new(2026, 3, 13));
        AddQuarters(stock, threeQuarters, Sales);
        AddYear(stock, 2023, year, new(2024, 3, 4), Sales);
        AddYear(stock, 2023, year, new(2026, 3, 13), Sales);
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);
        var today = await Facts(false).GetFinancialFact("XPOF", "revenue");
        today.Should().Contain($"{quarter} (derived)");
        (await Facts(true).GetFinancialFact("XPOF", "revenue")).Should().Be(today);

        (await LookUp(stock)).Should().Be(1);
        (await Facts(true).GetFinancialFact("XPOF", "revenue"))
            .Should()
            .Contain(
                labelledOnceLookedUp
                    ? $"{quarter} (derived, as first filed)"
                    : $"{quarter} (derived)"
            );
    }

    // Omnicell's fiscal 2016: its first revenue tag is restated and its second one, which the statement falls
    // back on, still states the year as first filed.
    [Theory]
    [InlineData(318_660, 228_465, "$90,195,000", true)]
    [InlineData(56_454, 40_086, "$16,368,000", false)]
    public async Task GetFinancialStatement_TheQuarterIsShownAtTheSameFigureAnyway_OnlyAnAgreeingReleaseLabelsIt(
        int year,
        int threeQuarters,
        string quarter,
        bool labelledOnceLookedUp
    )
    {
        var stock = await SeedRestatedYear(year, threeQuarters);
        AddQuarters(stock, threeQuarters, Sales);
        AddYear(stock, 2023, year, new(2024, 3, 4), Sales);
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);
        var today = await Income(false);
        today.Should().Contain($"{quarter} | USD | Derived quarter |");
        (await Income(true)).Should().Be(today);

        (await LookUp(stock)).Should().Be(1);
        (await Income(true))
            .Should()
            .Contain(
                labelledOnceLookedUp
                    ? $"{quarter} | USD | Derived quarter (as first"
                    : $"{quarter} | USD | Derived quarter |"
            );
    }

    [Fact]
    public async Task GetFinancialStatement_AnotherTagShowsAnotherFigure_ThatOneStays()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        AddQuarters(stock, 228_565, Sales);
        AddYear(stock, 2023, 318_660, new(2024, 3, 4), Sales);
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);
        var today = await Income(false);
        today.Should().Contain("$90,095,000 | USD | Derived quarter |");
        (await Income(true)).Should().Be(today);

        // The release confirms the other figure, which would still change the one shown.
        (await LookUp(stock))
            .Should()
            .Be(1);
        (await Income(true)).Should().Be(today);
    }

    // Two tags state the restated year in two currencies, so the release's figure is in neither for certain.
    [Fact]
    public async Task LookUp_AYearFiledInTwoCurrencies_IsStoredWithoutAUnitAndConfirmsNothing()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        AddQuarters(stock, 228_465, Sales);
        AddYear(stock, 2023, 318_660, new(2024, 3, 4), Sales);
        AddYear(stock, 2023, 317_660, new(2025, 3, 14), Sales);
        foreach (
            var fact in DbContext
                .Set<FinancialFact>()
                .Local.Where(fact => fact.FinancialConcept == Sales)
        )
            fact.Unit = "CAD";
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);

        (await LookUp(stock)).Should().Be(1);

        var stated = await Stated();
        stated.Unit.Should().BeNull();
        stated.Quarter.Should().Be(90_195m);
        (await Income(true)).Should().NotContain("$90,195,000");
        (await Income(true, showsUnchecked: true)).Should().Contain("$90,195,000");
    }

    [Fact]
    public async Task LookUp_SecondCurrencyArrivesAndLeaves_ReadsAgainAndUpdatesReaderOutcome()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);

        (await LookUp(stock)).Should().Be(1);
        (await Stated()).Unit.Should().Be("USD");
        (await OutcomeForUsd(stock)).Should().Be(FirstFiledReleaseOutcome.Agrees);
        (await Income(true)).Should().Contain("$90,195,000");

        await SeedSecondCurrency(stock, "CAD");

        (await LookUp(stock)).Should().Be(1);
        (await Stated()).Unit.Should().BeNull();
        (await OutcomeForUsd(stock)).Should().Be(FirstFiledReleaseOutcome.Unchecked);
        (await Income(true)).Should().NotContain("$90,195,000");
        (await Income(true, showsUnchecked: true)).Should().Contain("$90,195,000");

        await DbContext
            .Set<FinancialFact>()
            .Where(fact => fact.EquityIssuerId == stock.Id && fact.FinancialConceptId == Sales.Id)
            .ExecuteDeleteAsync();

        (await LookUp(stock)).Should().Be(1);
        (await Stated()).Unit.Should().Be("USD");
        (await OutcomeForUsd(stock)).Should().Be(FirstFiledReleaseOutcome.Agrees);
        (await Income(true)).Should().Contain("$90,195,000");
    }

    [Fact]
    public async Task LookUp_UnitMovesToAnotherSingleCurrency_ReadsAgainUnderNewUnit()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);

        (await LookUp(stock)).Should().Be(1);
        var first = await Stated();
        first.Unit.Should().Be("USD");
        first.Quarter.Should().Be(90_195m);

        await DbContext
            .Set<FinancialFact>()
            .Where(fact => fact.EquityIssuerId == stock.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(fact => fact.Unit, "CAD"));

        (await LookUp(stock)).Should().Be(1);
        var moved = await Stated();
        moved.Id.Should().NotBe(first.Id);
        moved.Unit.Should().Be("CAD");
        moved.Quarter.Should().Be(90_195m);
    }

    // Read stores the unit LookUp checks (including null when filed in two currencies), so a repeat sweep skips unchanged rows.
    [Theory]
    [InlineData(false, "USD")]
    [InlineData(true, null)]
    public async Task LookUp_UnchangedUnit_SkipsAndRewritesNothing(
        bool twoCurrencies,
        string expectedUnit
    )
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        if (twoCurrencies)
            await SeedSecondCurrency(stock, "CAD");
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);

        (await LookUp(stock)).Should().Be(1);
        var first = await Stated();
        first.Unit.Should().Be(expectedUnit);

        (await LookUp(stock)).Should().Be(0);
        var after = await Stated();
        after.Id.Should().Be(first.Id);
        after.CreationTime.Should().Be(first.CreationTime);
    }

    [Fact]
    public async Task LookUp_ReadsAYearAgainOnlyWhenAnotherTextIsStored()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        (await LookUp(stock)).Should().Be(1);
        (await LookUp(stock)).Should().Be(0);

        var release = await SeedRelease(stock, YearEndReleases.XponentialRevenue);
        (await LookUp(stock)).Should().Be(1);

        (await Stated())
            .Should()
            .BeEquivalentTo(
                new
                {
                    PeriodEnd = new DateOnly(2023, 12, 31),
                    Quarter = 90_195m,
                    Year = 318_660m,
                    QuarterRounding = 0.5m,
                    Unit = "USD",
                    DocumentId = release.Id,
                }
            );

        // A row an earlier version of the rule read is read again.
        await DbContext
            .Set<ReleaseStatedRevenue>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.Version, ReleaseStatedRevenue.CurrentVersion - 1)
                    .SetProperty(row => row.Unit, (string)null)
            );
        (await LookUp(stock)).Should().Be(1);
        (await Stated()).Unit.Should().Be("USD");

        // A second release at another figure: neither is believed.
        var second = await SeedRelease(
            stock,
            YearEndReleases.XponentialRevenue.Replace("90,195", "90,295"),
            ReleaseFiled.AddDays(7)
        );
        (await LookUp(stock)).Should().Be(1);
        (await Stated())
            .Should()
            .BeEquivalentTo(new { Quarter = (decimal?)null, DocumentId = (Guid?)null });

        // Its text is replaced under the same document, as a rebuilt filing's is.
        var document = await DbContext.Set<Document>().SingleAsync(d => d.Id == second.Id);
        document.ContentId = AddText(YearEndReleases.XponentialRevenue).Id;
        await DbContext.SaveChangesAsync();
        (await LookUp(stock)).Should().Be(1);
        (await Stated()).Quarter.Should().Be(90_195m);
        (await LookUp(stock)).Should().Be(0);
    }

    // The text that is still missing may state another figure.
    [Fact]
    public async Task LookUp_OneReleaseHasNoTextYet_LeavesTheYearUncheckedUntilAllAreRead()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);
        var late = await SeedRelease(stock, YearEndReleases.XponentialRevenue, new(2024, 3, 1));
        await SetLines(0);

        (await LookUp(stock)).Should().Be(1);
        (await Stated()).Quarter.Should().BeNull();
        (await LookUp(stock)).Should().Be(0);

        await SetLines(20);
        (await LookUp(stock)).Should().Be(1);
        (await Stated()).Quarter.Should().Be(90_195m);

        Task SetLines(int lines) =>
            DbContext
                .Set<Document>()
                .Where(document => document.Id == late.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(document => document.LineCount, lines));
    }

    // The 2025 report states 2023 under another tag, so the series shows that year and only labels the quarter it
    // already had: the figure is looked up all the same.
    [Theory]
    [InlineData(318_660, 228_465, "$90,195,000", true)]
    [InlineData(56_454, 40_086, "$16,368,000", false)]
    public async Task GetFinancialFact_AQuarterThatIsOnlyLabelled_KeepsItsFigureWhereTheReleaseStatesAnother(
        int year,
        int threeQuarters,
        string quarter,
        bool labelled
    )
    {
        var stock = AddCompany("XPOF", "Xponential Fitness, Inc.", "0001802156");
        AddQuarters(stock, threeQuarters);
        AddYear(stock, 2023, year, new(2024, 3, 4));
        AddFact(
            stock,
            new(2023, 1, 1),
            new(2023, 12, 31),
            year - 1_000m,
            SecFiscalPeriod.FullYear,
            new(2025, 3, 14),
            fiscalYear: 2024,
            concept: Sales
        );
        AddYear(stock, 2024, year, new(2025, 3, 14), Sales);
        var release = await SeedRelease(stock, YearEndReleases.XponentialRevenue);
        AddStatement(stock, release.Id, new(2025, 3, 14), year, year - 1_000m);
        await DbContext.SaveChangesAsync();
        (await Facts(false).GetFinancialFact("XPOF", "revenue"))
            .Should()
            .Contain($"{quarter} (derived)");

        (await LookUp(stock)).Should().Be(1);

        var facts = await Facts(true).GetFinancialFact("XPOF", "revenue");
        facts
            .Should()
            .Contain(labelled ? $"{quarter} (derived, as first filed)" : $"{quarter} (derived)");
    }

    // The next year's quarterly report moves a quarter under its own fiscal stamp: the series sees that and
    // withholds the fourth, the statement reads one stamp and does not.
    [Fact]
    public async Task LookUp_AYearOnlyTheStatementReadsAsFirstFiled_IsLookedUpToo()
    {
        var stock = await SeedRestatedYear(318_660, 228_465);
        AddFact(
            stock,
            new(2023, 1, 1),
            new(2023, 3, 31),
            70_000m,
            SecFiscalPeriod.Q1,
            new(2024, 5, 3),
            fiscalYear: 2024
        );
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);

        (await LookUp(stock)).Should().Be(1);

        (await Income(true)).Should().Contain("$90,195,000");
        (await Facts(true).GetFinancialFact("XPOF", "revenue")).Should().NotContain("$90,195,000");
    }

    // Under one tag or under two, in a domestic report or a foreign one.
    [Fact]
    public async Task NextIssuers_OffersOnlyCompaniesWhoseReportsStateAYearTwice()
    {
        var restated = await SeedRestatedYear(318_660, 228_465);
        var foreign = AddCompany("FRGN", "Foreign Company", "0000000003");
        AddAnnual(foreign, 100_000m, new(2024, 3, 1), DocumentType.TwentyF, Revenues);
        AddAnnual(foreign, 90_000m, new(2025, 3, 1), DocumentType.TwentyF, Sales);
        var other = AddCompany("SAME", "Same Company", "0000000002");
        AddYear(other, 2023, 100_000m, new(2024, 3, 1));
        AddYear(other, 2023, 100_000m, new(2025, 3, 1));
        await DbContext.SaveChangesAsync();

        var (page, found) = await Service(DbContext)
            .NextIssuers(DateTime.UtcNow, 50, [], CancellationToken.None);

        page.Should().HaveCount(3);
        found.Should().BeEquivalentTo([restated.Id, foreign.Id]);
        (await LookUp(other)).Should().Be(0);
        (await DbContext.Set<ReleaseStatedRevenue>().AnyAsync()).Should().BeFalse();

        void AddAnnual(
            EquityIssuer stock,
            decimal thousands,
            DateOnly filed,
            DocumentType form,
            FinancialConcept concept
        ) =>
            AddFact(
                stock,
                new(2023, 1, 1),
                new(2023, 12, 31),
                thousands,
                SecFiscalPeriod.FullYear,
                filed,
                concept: concept,
                form: form
            );
    }

    [Fact]
    public async Task NextIssuers_TakesTheLongestUncheckedFirstAndLeavesOutTheWaiting()
    {
        var checkedToday = AddCompany("AAA", "Checked today", "0000000001");
        var checkedBefore = AddCompany("BBB", "Checked before", "0000000002");
        var never = AddCompany("CCC", "Never checked", "0000000003");
        var waiting = AddCompany("DDD", "Failed a moment ago", "0000000004");
        await DbContext.SaveChangesAsync();
        var today = DateTime.UtcNow.Date;
        await Service(DbContext).MarkChecked([checkedBefore.Id], today.AddDays(-3), default);
        await Service(DbContext).MarkChecked([checkedToday.Id], today, default);

        (await Next()).Should().Equal(never.Id, checkedBefore.Id);

        await Service(DbContext).MarkChecked([never.Id, checkedBefore.Id], today, default);
        (await Next()).Should().BeEmpty();

        async Task<List<Guid>> Next() =>
            (
                await Service(DbContext)
                    .NextIssuers(today, 50, [waiting.Id], CancellationToken.None)
            ).Page;
    }

    // Three companies in a row whose files cannot be read end the cycle; the next one goes past them.
    [Fact]
    public async Task Sweep_CompaniesThatFail_DoNotHoldTheOthersBack()
    {
        var stocks = new List<EquityIssuer>();
        for (var i = 0; i < 4; i++)
        {
            var stock = AddCompany($"XP{i}", "Xponential Fitness, Inc.", $"000180215{i}");
            AddRestatedYear(stock, 318_660, 228_465);
            await SeedRelease(stock, i.ToString());
            stocks.Add(stock);
        }
        var files = Substitute.For<IFileManager>();
        files.GetContent(null).ThrowsAsyncForAnyArgs(new IOException("The file store is down."));
        await using var services = Services(files);
        var worker = new Worker(services.GetRequiredService<IServiceScopeFactory>());

        await worker.Cycle();
        (await Looked()).Should().Be(0);

        files.ClearSubstitute();
        files
            .GetContent(null)
            .ReturnsForAnyArgs(Encoding.UTF8.GetBytes(YearEndReleases.XponentialRevenue));
        await worker.Cycle();
        (await Looked()).Should().Be(1);

        Task<int> Looked() => DbContext.Set<ReleaseStatedRevenue>().CountAsync();
    }

    [Fact]
    public async Task Sweep_TwoReleaseBatches_AdmitsAWaitingJobBetweenThem()
    {
        var stock = AddCompany("XPOF", "Xponential Fitness, Inc.", "0001802151");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        const string text = "The company announced a quarterly dividend.";
        await SeedRelease(stock, text, today);
        await SeedRelease(stock, text, today.AddDays(-1));

        using var gate = new WorkerCycleGate(
            Options.Create(new WorkerCycleGateOptions { MaxConcurrentCycles = 1 })
        );
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var competingJob = new TaskCompletionSource<Task<IDisposable>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var reads = 0;
        var files = Substitute.For<IFileManager>();
        files
            .GetContent(null)
            .ReturnsForAnyArgs(_ =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                    competingJob.SetResult(gate.Acquire(timeout.Token).AsTask());
                return Encoding.UTF8.GetBytes(text);
            });
        await using var services = Services(files, gate);
        using var worker = new Worker(services.GetRequiredService<IServiceScopeFactory>(), 1);
        var cycle = worker.Cycle(timeout.Token);

        var admission = await competingJob.Task.WaitAsync(timeout.Token);
        using (await admission.WaitAsync(timeout.Token))
            (await DbContext.Set<ReleaseStatementRead>().CountAsync(timeout.Token)).Should().Be(1);

        await cycle.WaitAsync(timeout.Token);
        (await DbContext.Set<ReleaseStatementRead>().CountAsync(timeout.Token)).Should().Be(2);
    }

    private ServiceProvider Services(IFileManager files, WorkerCycleGate gate = null) =>
        new ServiceCollection()
            .AddSingleton(gate ?? new WorkerCycleGate(Options.Create(new WorkerCycleGateOptions())))
            .AddScoped(_ => Fixture.CreateDbContext())
            .AddScoped(services => new DocumentRepository(
                services.GetRequiredService<EquiblesFinancialDbContext>()
            ))
            .AddScoped(services => new ReleaseStatementReadRepository(
                services.GetRequiredService<EquiblesFinancialDbContext>()
            ))
            .AddScoped(services => new ReleaseStatementReadService(
                new FinancialFactRepository(
                    services.GetRequiredService<EquiblesFinancialDbContext>()
                ),
                new ReportedFinancialStatementRepository(
                    services.GetRequiredService<EquiblesFinancialDbContext>()
                ),
                services.GetRequiredService<ReleaseStatementReadRepository>(),
                files
            ))
            .AddScoped(services =>
                Service(services.GetRequiredService<EquiblesFinancialDbContext>(), files)
            )
            .BuildServiceProvider();

    private sealed class Worker(IServiceScopeFactory scopes, int batchSize = 100)
        : ReleaseStatementsWorker(
            NullLogger<ReleaseStatementsWorker>(),
            scopes,
            new ErrorReporter(scopes, NullLogger<ErrorReporter>()),
            Options.Create(
                new ReleaseStatementsOptions
                {
                    LookbackDays = 1,
                    StatedQuarterLookbackDays = 1,
                    BatchSize = batchSize,
                }
            )
        )
    {
        public Task Cycle(CancellationToken cancellationToken = default) =>
            DoWork(cancellationToken);
    }

    // The report's income statement over its own year and the one before, in thousands.
    private void AddStatement(
        EquityIssuer stock,
        Guid documentId,
        DateOnly filed,
        decimal current,
        decimal prior
    )
    {
        DbContext
            .Set<ReportedFinancialStatement>()
            .Add(
                new ReportedFinancialStatement
                {
                    EquityIssuerId = stock.Id,
                    DocumentId = documentId,
                    AccessionNumber = $"{stock.Cik}-{filed:yyMMdd}",
                    Kind = ReportedStatementKind.Income,
                    RoleUri = "http://example.com/role/Operations",
                    FiscalYear = 2024,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    PrimaryPeriodEnd = new(2024, 12, 31),
                    Form = DocumentType.TenK,
                    FiledDate = filed,
                    Scale = 1_000,
                    Payload = JsonSerializer.Serialize(
                        new ReportedStatementPayload
                        {
                            Columns = [Column(2024), Column(2023)],
                            Rows =
                            [
                                Row(Sales.Tag, current, prior),
                                Row("CostOfRevenue", current / 2, prior / 2),
                            ],
                        }
                    ),
                }
            );

        static ReportedStatementColumn Column(int year) =>
            new()
            {
                PeriodEnd = new(year, 12, 31),
                Duration = "12 Months Ended",
                Currency = "USD",
                Scale = 1_000,
            };

        static ReportedStatementRow Row(string concept, params decimal?[] values) =>
            new()
            {
                Taxonomy = "us-gaap",
                Concept = concept,
                Values = [.. values],
            };
    }

    private Task<string> Income(bool optedIn, bool showsUnchecked = false) =>
        Statement("XPOF", 2023, optedIn, showsUnchecked);

    private Task<ReleaseStatedRevenue> Stated() =>
        DbContext.Set<ReleaseStatedRevenue>().AsNoTracking().SingleAsync();

    private async Task SeedSecondCurrency(EquityIssuer stock, string unit)
    {
        AddQuarters(stock, 228_465, Sales);
        AddYear(stock, 2023, 318_660, new(2024, 3, 4), Sales);
        AddYear(stock, 2023, 317_660, new(2025, 3, 14), Sales);
        // Only the facts just added are unsaved. Reading a navigation of every tracked fact would load it lazily
        // and change the tracked set under the loop.
        var added = DbContext
            .ChangeTracker.Entries<FinancialFact>()
            .Where(entry => entry.State == EntityState.Added)
            .Select(entry => entry.Entity)
            .ToList();
        foreach (var fact in added)
            fact.Unit = unit;
        await DbContext.SaveChangesAsync();
    }

    private async Task<FirstFiledReleaseOutcome> OutcomeForUsd(EquityIssuer stock)
    {
        var stated = await Stated();
        var usdFacts = await DbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(fact =>
                fact.EquityIssuerId == stock.Id
                && fact.FinancialConceptId == Revenues.Id
                && fact.Unit == "USD"
                && fact.PeriodEnd.Year == 2023
            )
            .ToListAsync();
        var annual = usdFacts
            .Where(fact => fact.FiscalPeriod == SecFiscalPeriod.FullYear)
            .OrderBy(fact => fact.FiledDate)
            .First();
        var quarters = usdFacts
            .Where(fact => fact.FiscalPeriod != SecFiscalPeriod.FullYear)
            .Select(fact => new FiledFactVersion(fact))
            .ToList();
        var year = new FirstFiledYear<FiledFactVersion>(
            FirstFiledOutcome.AsFirstFiled,
            new FiledFactVersion(annual),
            quarters
        );
        return new FirstFiledReleaseChecks([stated]).Of(year);
    }

    // The 2024 report lowers 2023 by 1M. The quarters, in thousands, are as filed.
    private async Task<EquityIssuer> SeedRestatedYear(
        int year,
        int threeQuarters,
        FinancialConcept restatedUnder = null
    )
    {
        var stock = AddCompany("XPOF", "Xponential Fitness, Inc.", "0001802156");
        AddRestatedYear(stock, year, threeQuarters, restatedUnder);
        await DbContext.SaveChangesAsync();
        return stock;
    }

    private void AddRestatedYear(
        EquityIssuer stock,
        int year,
        int threeQuarters,
        FinancialConcept restatedUnder = null
    )
    {
        AddQuarters(stock, threeQuarters);
        AddYear(stock, 2023, year, new(2024, 3, 4));
        AddYear(stock, 2023, year - 1_000m, new(2025, 3, 14), restatedUnder);
        AddYear(stock, 2024, year, new(2025, 3, 14), restatedUnder);
    }

    private void AddQuarters(EquityIssuer stock, int threeQuarters, FinancialConcept concept = null)
    {
        var each = threeQuarters / 3;
        AddFact(
            stock,
            new(2023, 1, 1),
            new(2023, 3, 31),
            each,
            SecFiscalPeriod.Q1,
            new(2023, 5, 5),
            concept: concept
        );
        AddFact(
            stock,
            new(2023, 4, 1),
            new(2023, 6, 30),
            each,
            SecFiscalPeriod.Q2,
            new(2023, 8, 4),
            concept: concept
        );
        AddFact(
            stock,
            new(2023, 7, 1),
            new(2023, 9, 30),
            threeQuarters - 2 * each,
            SecFiscalPeriod.Q3,
            new(2023, 11, 3),
            concept: concept
        );
    }

    private void AddYear(
        EquityIssuer stock,
        int year,
        decimal thousands,
        DateOnly filed,
        FinancialConcept concept = null
    ) =>
        AddFact(
            stock,
            new(year, 1, 1),
            new(year, 12, 31),
            thousands,
            SecFiscalPeriod.FullYear,
            filed,
            concept: concept
        );
}
