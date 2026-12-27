using Equibles.CommonStocks.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public class CusipHolderContinuityServiceTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Old = "000001100";
    private const string Next = "000009100";
    private static readonly DateTime Oldest = new(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Before = new(2021, 9, 30);
    private static readonly DateOnly After = new(2021, 12, 31);
    private static readonly DateOnly FirstEnd = new(2023, 3, 31);
    private static readonly DateOnly SecondEnd = new(2023, 6, 30);

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CO", Name: "Company");
        await using var context = fixture.CreateDbContext();
        context.Add(issuer);
        context.Add(
            new CusipHandoverCandidate
            {
                EquityIssuerId = issuer.Id,
                Cusip = Old,
                Symbol = "CO",
                LastSettledOn = new(2021, 11, 10),
                QuarterBefore = Before,
                QuarterAfter = After,
                ComparedCusips = [Next],
            }
        );
        context.Add(Archive("2023q1_form13f.zip"));
        for (var filer = 0; filer < 6; filer++)
        {
            context.Add(Filing(Old, Before, $"{filer}", 1003 + filer));
            context.Add(Filing(Next, After, $"{filer}", 1003 + filer));
            context.Add(Filing(Old, new(2021, 6, 30), $"{filer}", 700));
        }
        // Five filers name the next number before the change, and the old one at the end of the window.
        for (var filer = 0; filer < 5; filer++)
        {
            context.Add(Filing(Next, new(2021, 6, 30), $"{filer}", 700));
            context.Add(Filing(Old, new(2022, 9, 30), $"{filer}", 700));
        }
        // Neither an amendment, nor options alone, nor a filing without plain quantities is a holder.
        context.AddRange(
            Filing(Old, Before, "20", 5001, row => row.IsAmendment = true),
            Filing(Old, Before, "21", null),
            Filing(Next, After, "22", 5001, row => row.PositionsRead = false)
        );
        await context.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Refresh_BothNumbersReadThroughTheNewestArchive_StoresTheirFigures()
    {
        await ReadThrough(Old, FirstEnd);
        await ReadThrough(Next, FirstEnd);

        await Refresh();

        var row = (await Rows()).Single();
        (row.QuarterBefore, row.QuarterAfter).Should().Be((Before, After));
        (row.Before, row.After, row.Common, row.SameCount).Should().Be((6, 6, 6, 6));
        row.Shown.Should().BeTrue();
        row.MovedOn.Should().Be(After);
        row.MovedSameCount.Should().Be(6);
        row.ReadsMoved.Should().BeFalse();
        row.MostFilersBefore.Should().Be(6);
        (row.QuartersInUseBefore, row.AreHeldTogether).Should().Be((1, true));
        (row.MostFilersAtEnd, row.IsUsedLate).Should().Be((5, true));
        row.ArchivesReadThrough.Should().Be(FirstEnd);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refresh_OneNumberNotReadThrough_StoresNoRow(bool oldRead)
    {
        await ReadThrough(oldRead ? Old : Next, FirstEnd);

        await Refresh();

        (await Rows()).Should().BeEmpty("no row says the holders are unread, not gone");
    }

    [Fact]
    public async Task Refresh_NewerArchive_KeepsTheRowUntilItIsReadForBoth()
    {
        await ReadThrough(Old, FirstEnd);
        await ReadThrough(Next, FirstEnd);
        await Refresh();
        await using (var context = fixture.CreateDbContext())
        {
            context.AddRange(
                Archive("2023q2_form13f.zip"),
                Filing(Old, Before, "30", 7001),
                Filing(Next, After, "30", 7001)
            );
            await context.SaveChangesAsync();
        }
        await ReadThrough(Old, SecondEnd);

        await Refresh();
        (await Rows()).Single().ArchivesReadThrough.Should().Be(FirstEnd);
        (await Rows()).Single().SameCount.Should().Be(6);

        await ReadThrough(Next, SecondEnd);
        await Refresh();
        (await Rows()).Single().ArchivesReadThrough.Should().Be(SecondEnd);
        (await Rows()).Single().SameCount.Should().Be(7);
    }

    [Fact]
    public async Task Refresh_NothingReadSince_LeavesTheRowAlone()
    {
        await ReadThrough(Old, FirstEnd);
        await ReadThrough(Next, FirstEnd);
        await Refresh();
        var first = (await Rows()).Single();

        await Refresh();

        (await Rows()).Single().Should().BeEquivalentTo(first);
    }

    [Fact]
    public async Task Refresh_CandidateIsComparedWithAnotherNumber_ReplacesTheRow()
    {
        await ReadThrough(Old, FirstEnd);
        await ReadThrough(Next, FirstEnd);
        await ReadThrough("000004100", FirstEnd);
        await Refresh();
        await using (var context = fixture.CreateDbContext())
        {
            (await context.Set<CusipHandoverCandidate>().SingleAsync()).ComparedCusips =
            [
                "000004100",
            ];
            await context.SaveChangesAsync();
        }

        await Refresh();

        var row = (await Rows()).Single();
        row.ComparedCusip.Should().Be("000004100");
        (row.Before, row.After, row.Shown).Should().Be((6, 0, false));
    }

    // The window then ends on 31 March 2023, whose reports the newest archive cannot hold.
    [Fact]
    public async Task Refresh_ReportsOfTheWindowNotDueYet_DropsTheRowAndWaits()
    {
        await ReadThrough(Old, FirstEnd);
        await ReadThrough(Next, FirstEnd);
        await Refresh();
        (await Rows()).Should().ContainSingle();
        await using (var context = fixture.CreateDbContext())
        {
            (await context.Set<CusipHandoverCandidate>().SingleAsync()).QuarterAfter = new(
                2022,
                6,
                30
            );
            await context.SaveChangesAsync();
        }

        await Refresh();
        (await Rows()).Should().BeEmpty();

        await using (var context = fixture.CreateDbContext())
        {
            context.Add(Archive("2023q2_form13f.zip"));
            await context.SaveChangesAsync();
        }
        await ReadThrough(Old, SecondEnd);
        await ReadThrough(Next, SecondEnd);
        await Refresh();
        (await Rows()).Single().QuarterAfter.Should().Be(new DateOnly(2022, 6, 30));
    }

    // A compared number is read for the quarter-ends of the window alone.
    private async Task ReadThrough(string cusip, DateOnly end)
    {
        await using var context = fixture.CreateDbContext();
        await context.Set<CusipArchiveRead>().Where(row => row.Cusip == cusip).ExecuteDeleteAsync();
        DateOnly?[] quarters =
            cusip == Old
                ? [null]
                :
                [
                    new(2021, 3, 31),
                    new(2021, 6, 30),
                    Before,
                    After,
                    new(2022, 3, 31),
                    new(2022, 6, 30),
                    new(2022, 9, 30),
                    new(2022, 12, 31),
                    new(2023, 3, 31),
                ];
        context.AddRange(
            quarters.Select(quarter => new CusipArchiveRead
            {
                Cusip = cusip,
                ReportDate = quarter,
                ReadThrough = end,
            })
        );
        await context.SaveChangesAsync();
    }

    private static ProcessedDataSet Archive(string name) =>
        new() { FileName = name, ParserVersion = ProcessedDataSet.CurrentParserVersion };

    private static CusipArchiveFiling Filing(
        string cusip,
        DateOnly quarter,
        string filer,
        long? shares,
        Action<CusipArchiveFiling> alter = null
    )
    {
        var filing = new CusipArchiveFiling
        {
            Cusip = cusip,
            AccessionNumber = $"{filer}-{quarter:yyyyMMdd}",
            FilerCik = filer,
            ReportDate = quarter,
            FilingDate = quarter.AddDays(40),
            PositionsRead = true,
            Shares = shares,
        };
        alter?.Invoke(filing);
        return filing;
    }

    private async Task Refresh()
    {
        await using var context = fixture.CreateDbContext();
        var candidates = new CusipHandoverCandidateRepository(context);
        var reads = new CusipArchiveReadRepository(context);
        var filings = new CusipArchiveFilingRepository(context);
        await new CusipHolderContinuityService(
            new CusipArchiveEvidenceService(
                candidates,
                new CusipHandoverVerdictRepository(context),
                new LateCusipSeriesRepository(context),
                reads,
                filings,
                new ProcessedDataSetRepository(context),
                new HoldingsDataSetClient(
                    Substitute.For<ISecEdgarClient>(),
                    NullLogger<HoldingsDataSetClient>.Instance
                ),
                new ErrorReporter(
                    Substitute.For<IServiceScopeFactory>(),
                    NullLogger<ErrorReporter>.Instance
                ),
                NullLogger<CusipArchiveEvidenceService>.Instance
            ),
            candidates,
            new CusipHolderContinuityRepository(context),
            reads,
            filings,
            NullLogger<CusipHolderContinuityService>.Instance
        ).Refresh(Oldest, CancellationToken.None);
    }

    private async Task<List<CusipHolderContinuity>> Rows()
    {
        await using var context = fixture.CreateDbContext(options =>
            options.UseLazyLoadingProxies(false)
        );
        return await context.Set<CusipHolderContinuity>().AsNoTracking().ToListAsync();
    }
}
