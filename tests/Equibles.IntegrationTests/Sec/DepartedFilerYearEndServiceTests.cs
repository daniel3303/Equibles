using System.Net;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A filer whose listing stopped trading is read only while its stored annual reports are current
/// and close on another month than its recorded year end, and takes only the year end its own
/// annual reports state in EDGAR's filing index.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class DepartedFilerYearEndServiceTests : ParadeDbMcpTestBase
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    // The newest December year end, always within the window the reports stay current.
    private static readonly DateOnly LastDecember = new(Today.Year - 1, 12, 31);

    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();

    public DepartedFilerYearEndServiceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task DepartedFilerWithCurrentReportsOnAnotherMonth_TakesTheirYearEndAndNothingElse()
    {
        var issuer = await SeedIssuer("0000001101", active: false, month: 6, day: 30);
        await SeedAnnualReports(issuer, LastDecember, LastDecember.AddYears(-1));
        var index = Index("0000001101", LastDecember, LastDecember.AddYears(-1));
        index.Sic = "6282";
        index.StateOfIncorporation = "DE";
        _edgar.GetCompanyMetadata("0000001101").Returns(index);

        (await Sut().Run(CancellationToken.None)).Should().BeTrue();

        (await Stored(issuer.Id))
            .Should()
            .BeEquivalentTo(
                new
                {
                    FiscalYearEndMonth = (int?)12,
                    FiscalYearEndDay = (int?)31,
                    FiscalYearEndMonthBeforeChange = (int?)6,
                    // The record may describe an acquirer by now.
                    Sic = (string)null,
                    StateOfIncorporation = (string)null,
                    SecRegistrantProfileReadOn = (DateOnly?)null,
                }
            );
    }

    [Fact]
    public async Task FollowedIssuer_AndDepartedFilerWithoutCurrentReports_AreNeverRead()
    {
        var followed = await SeedIssuer("0000001201", active: true, month: 6, day: 30);
        await SeedAnnualReports(followed, LastDecember, LastDecember.AddYears(-1));
        var longGone = await SeedIssuer("0000001202", active: false, month: 6, day: 30);
        await SeedAnnualReports(longGone, LastDecember.AddYears(-2), LastDecember.AddYears(-3));

        (await Sut().Run(CancellationToken.None)).Should().BeTrue();

        await _edgar.DidNotReceive().GetCompanyMetadata(Arg.Any<string>());
    }

    [Fact]
    public async Task Run_ArchiveOnlyAnnualReports_LeaveDepartedIssuerOutOfReconciliation()
    {
        var archived = await SeedIssuer("0000001701", active: false, month: 6, day: 30);
        var live = await SeedIssuer("0000001702", active: false, month: 6, day: 30);
        await SeedAnnualReports(archived, LastDecember);
        await SeedAnnualReports(live, LastDecember);
        var document = await DbContext
            .Set<Document>()
            .SingleAsync(d => d.EquityIssuerId == archived.Id);
        document.AccessionNumber = "0000001701-26-000001";
        DbContext.Add(
            new SecArchiveDocument
            {
                Document = document,
                AccessionNumber = document.AccessionNumber,
                FilingDate = document.ReportingDate,
                Form = "10-K",
                FilerCik = "1701",
            }
        );
        await DbContext.SaveChangesAsync();
        _edgar
            .GetCompanyMetadata(Arg.Any<string>())
            .Returns(call => Index(call.Arg<string>(), LastDecember, LastDecember.AddYears(-1)));

        (await Sut().Run(CancellationToken.None)).Should().BeTrue();

        await _edgar.Received(1).GetCompanyMetadata(live.Cik);
        await _edgar.DidNotReceive().GetCompanyMetadata(archived.Cik);
        (await Stored(archived.Id)).FiscalYearEndMonth.Should().Be(6);
        (await Stored(live.Id)).FiscalYearEndMonth.Should().Be(12);
    }

    [Fact]
    public async Task DepartedFilerWhoseReportsCloseOnItsRecordedMonth_IsNeverRead()
    {
        // A 52/53-week December year is recorded on its early-January day.
        var issuer = await SeedIssuer("0000001301", active: false, month: 1, day: 3);
        await SeedAnnualReports(issuer, LastDecember.AddDays(-3), LastDecember.AddDays(-367));

        await Sut().Run(CancellationToken.None);

        await _edgar.DidNotReceive().GetCompanyMetadata(Arg.Any<string>());
    }

    [Fact]
    public async Task FilingIndexWithATransitionReport_KeepsTheRecordedYearEnd()
    {
        // The stored reports hold no transition report, so they still show the replaced calendar.
        var transitionEnd = MonthEnd(Today.AddMonths(-2));
        var replacedEnd = MonthEnd(Today.AddMonths(-8));
        var issuer = await SeedIssuer(
            "0000001401",
            active: false,
            month: transitionEnd.Month,
            day: transitionEnd.Day
        );
        await SeedAnnualReports(issuer, replacedEnd, MonthEnd(replacedEnd.AddYears(-1)));
        _edgar
            .GetCompanyMetadata("0000001401")
            .Returns(
                Index("0000001401", transitionEnd, replacedEnd, MonthEnd(replacedEnd.AddYears(-1)))
            );

        await Sut().Run(CancellationToken.None);

        await _edgar.Received(1).GetCompanyMetadata("0000001401");
        (await Stored(issuer.Id))
            .Should()
            .BeEquivalentTo(
                new
                {
                    FiscalYearEndMonth = (int?)transitionEnd.Month,
                    FiscalYearEndMonthChangedAt = (DateTime?)null,
                }
            );
    }

    [Fact]
    public async Task TransitionReportClosingAYearAfterTheLastOrdinaryYear_KeepsTheRecordedYearEnd()
    {
        var issuer = await SeedIssuer("0000001451", active: false, month: 6, day: 30);
        await SeedAnnualReports(issuer, LastDecember, LastDecember.AddYears(-1));
        var index = Index("0000001451", LastDecember.AddDays(-12), LastDecember.AddYears(-1));
        index.TransitionAnnualReportPeriodEnds = [LastDecember.AddDays(-12)];
        _edgar.GetCompanyMetadata("0000001451").Returns(index);

        await Sut().Run(CancellationToken.None);

        (await Stored(issuer.Id)).FiscalYearEndMonth.Should().Be(6);
    }

    [Fact]
    public async Task FilerThatRelistsWhileItsIndexIsRead_IsLeftToTheFilingScraper()
    {
        var issuer = await SeedIssuer("0000001461", active: false, month: 6, day: 30);
        await SeedAnnualReports(issuer, LastDecember, LastDecember.AddYears(-1));
        _edgar
            .GetCompanyMetadata("0000001461")
            .Returns(async _ =>
            {
                await using var other = Fixture.CreateDbContext();
                await other
                    .Set<EquityListing>()
                    .Where(listing => listing.Security.EquityIssuerId == issuer.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(listing => listing.Active, true));
                return Index("0000001461", LastDecember, LastDecember.AddYears(-1));
            });

        await Sut().Run(CancellationToken.None);

        (await Stored(issuer.Id)).FiscalYearEndMonth.Should().Be(6);
    }

    [Fact]
    public async Task ReplyNamingAnotherCik_ChangesNothing()
    {
        var issuer = await SeedIssuer("0000001501", active: false, month: 6, day: 30);
        await SeedAnnualReports(issuer, LastDecember, LastDecember.AddYears(-1));
        _edgar
            .GetCompanyMetadata("0000001501")
            .Returns(Index("0000009999", LastDecember, LastDecember.AddYears(-1)));

        await Sut().Run(CancellationToken.None);

        (await Stored(issuer.Id)).FiscalYearEndMonth.Should().Be(6);
    }

    [Fact]
    public async Task SecOutage_EndsThePassAndSaysSo()
    {
        foreach (var cik in new[] { "0000001601", "0000001602" })
        {
            var issuer = await SeedIssuer(cik, active: false, month: 6, day: 30);
            await SeedAnnualReports(issuer, LastDecember, LastDecember.AddYears(-1));
        }
        _edgar
            .GetCompanyMetadata(Arg.Any<string>())
            .ThrowsAsync(new HttpRequestException("down", null, HttpStatusCode.ServiceUnavailable));

        (await Sut().Run(CancellationToken.None)).Should().BeFalse();

        await _edgar.Received(1).GetCompanyMetadata(Arg.Any<string>());
    }

    private DepartedFilerYearEndService Sut()
    {
        var repository = new EquityIssuerRepository(DbContext);
        return new DepartedFilerYearEndService(
            _edgar,
            repository,
            new DocumentRepository(DbContext),
            new EquityIdentityManager(repository, Substitute.For<IBus>()),
            NullLogger<DepartedFilerYearEndService>()
        );
    }

    private static DateOnly MonthEnd(DateOnly day) =>
        new(day.Year, day.Month, DateTime.DaysInMonth(day.Year, day.Month));

    private static CompanyMetadata Index(string filerCik, params DateOnly[] annualPeriodEnds) =>
        new() { FilerCik = filerCik, AnnualReportPeriodEnds = [.. annualPeriodEnds] };

    private async Task<EquityIssuer> SeedIssuer(string cik, bool active, int month, int day)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "T" + cik[^4..],
            Name: "Issuer " + cik,
            Cik: cik,
            Active: active,
            FiscalYearEndMonth: month,
            FiscalYearEndDay: day
        );
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    private async Task SeedAnnualReports(EquityIssuer issuer, params DateOnly[] periodEnds)
    {
        foreach (var periodEnd in periodEnds)
        {
            var file = new File
            {
                Name = "10k",
                Extension = "txt",
                ContentType = "text/plain",
                Size = 1,
                FileContent = new FileContent { Bytes = [0x20] },
            };
            DbContext.Add(file);
            DbContext.Add(
                new Document
                {
                    EquityIssuerId = issuer.Id,
                    Content = file,
                    ContentId = file.Id,
                    DocumentType = DocumentType.TenK,
                    ReportingDate = periodEnd.AddDays(60),
                    ReportingForDate = periodEnd,
                }
            );
        }
        await DbContext.SaveChangesAsync();
    }

    private async Task<EquityIssuer> Stored(Guid id)
    {
        await using var verify = Fixture.CreateDbContext();
        return await verify.Set<EquityIssuer>().AsNoTracking().SingleAsync(i => i.Id == id);
    }
}
