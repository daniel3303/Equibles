using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class FundPortfolioSnapshotTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    [Fact]
    public async Task SnapshotPagesAtTheDatabaseAndKeepsHeaderBeyondTheLastRow()
    {
        var filing = Filing(4);
        for (var i = 1; i <= 4; i++)
            filing.Holdings.Add(
                new NportHolding
                {
                    Id = new Guid(i, 0, 0, new byte[8]),
                    Name = $"Position {i}",
                    ValueUsd = 10,
                }
            );
        DbContext.Add(filing);
        await DbContext.SaveChangesAsync();
        var counter = new ReadCounter();
        await using var db = Fixture.CreateDbContext(options => options.AddInterceptors(counter));
        var repository = new NportFilingRepository(db);

        var page = await repository.GetPortfolioSnapshot(filing.Id, 1, 2);

        page.Holdings.Select(h => h.Name).Should().Equal("Position 2", "Position 3");
        page.TotalHoldings.Should().Be(4);
        page.ReportedHoldingCount.Should().Be(4);
        page.NetAssets.Should().Be(1_000_000);
        page.HoldingsCoverage.Should().Be("fullPortfolio");
        counter.Commands.Should().ContainSingle();
        counter
            .ReadCount.Should()
            .BeInRange(2, 3, "only the requested rows, plus EOF, cross the database boundary");
        db.ChangeTracker.Entries<NportHolding>().Should().BeEmpty();

        counter.Commands.Clear();
        var pastEnd = await repository.GetPortfolioSnapshot(filing.Id, 4, 2);
        pastEnd.Holdings.Should().BeEmpty();
        pastEnd.TotalHoldings.Should().Be(4);
        pastEnd.ReportPeriodDate.Should().Be(filing.ReportPeriodDate);
        pastEnd.HoldingsCoverage.Should().Be("fullPortfolio");
        counter.Commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData(0, "fullPortfolio")]
    [InlineData(5, "trackedEquitiesOnly")]
    [InlineData(null, "unknown")]
    public async Task EmptyReportRetainsItsFactsAndDiffersFromAMissingReport(
        int? reported,
        string coverage
    )
    {
        var filing = Filing(reported);
        DbContext.Add(filing);
        await DbContext.SaveChangesAsync();
        var repository = new NportFilingRepository(DbContext);

        var snapshot = await repository.GetPortfolioSnapshot(filing.Id, 0, 10);

        snapshot.TotalHoldings.Should().Be(0);
        snapshot.ReportedHoldingCount.Should().Be(reported);
        snapshot.HoldingsCoverage.Should().Be(coverage);
        snapshot.NetAssets.Should().Be(filing.NetAssets);
        (await repository.GetPortfolioSnapshot(Guid.NewGuid(), 0, 10)).Should().BeNull();
    }

    [Theory]
    [InlineData(false, 1, "full reported portfolio")]
    [InlineData(true, 2, "partial portfolio")]
    [InlineData(false, null, "unknown")]
    [InlineData(true, 0, "unknown")]
    public async Task ProfileUsesSelectedReportAndCountsRegardlessOfIngestionRoute(
        bool trackedIssuer,
        int? reported,
        string coverage
    )
    {
        var filing = Filing(reported);
        if (trackedIssuer)
        {
            filing.Issuer = new EquityIssuer { Name = "Filed registrant", Cik = "0000000991" };
            filing.RegistrantCik = null;
        }
        filing.Holdings.Add(new NportHolding { Name = "Selected position", ValueUsd = 10 });
        var series = new FundSeries
        {
            IdentityKey = trackedIssuer
                ? $"cs:{filing.Issuer.Id}:S000000001"
                : "rc:0000000991:S000000001",
            Issuer = filing.Issuer,
            Slug = "fund-s000000001",
            SeriesId = filing.SeriesId,
            RegistrantCik = filing.RegistrantCik,
            SeriesName = "Selected fund",
            RegistrantName = "Filed registrant",
            LatestNportFilingId = filing.Id,
            LatestReportPeriodDate = new(2020, 1, 1),
            PositionCount = 99,
            ReportedHoldingCount = 100,
        };
        var newer = Filing(1);
        newer.AccessionNumber = "newer-unselected";
        newer.ReportPeriodDate = filing.ReportPeriodDate.AddMonths(1);
        newer.Holdings.Add(new NportHolding { Name = "Unselected position", ValueUsd = 999 });
        DbContext.AddRange(filing, series, newer);
        await DbContext.SaveChangesAsync();
        var tools = new FundDirectoryTools(
            new FundSeriesRepository(DbContext),
            new NportFilingRepository(DbContext),
            ErrorManager,
            NullLogger<FundDirectoryTools>()
        );

        var result = await tools.GetFundProfile(series.Slug);

        result
            .Should()
            .Contain("Selected position")
            .And.NotContain("Unselected position")
            .And.Contain("reported 2026-07-31")
            .And.Contain("1 stored holdings")
            .And.Contain($"coverage: {coverage}");
    }

    [Fact]
    public async Task ProfileNamesAContractByItsTermsAndShowsItsNotionalBesideItsValue()
    {
        var filing = Filing(3);
        filing.Holdings.Add(new NportHolding { Name = "Plain share", ValueUsd = 30 });
        filing.Holdings.Add(new NportHolding { AssetCategory = "DE", ValueUsd = 10 });
        filing.Holdings.Add(
            new NportHolding
            {
                AssetCategory = "DE",
                ValueUsd = 20,
                Derivatives =
                [
                    new NportDerivative
                    {
                        Category = "SWP",
                        CounterpartyName = "Example Bank",
                        ReferenceName = "NASDAQ-100 Index",
                        NotionalAmount = 5000,
                        NotionalCurrency = "EUR",
                    },
                    new NportDerivative
                    {
                        Ordinal = 1,
                        Part = NportDerivativePart.Component,
                        ReferenceName = "Listed component",
                    },
                    new NportDerivative
                    {
                        Ordinal = 2,
                        Part = NportDerivativePart.Identifier,
                        ReferenceOtherIdentifier = "BBG000C6K6G9",
                        ReferenceOtherDescription = "FIGI",
                    },
                ],
            }
        );
        var series = new FundSeries
        {
            IdentityKey = "rc:0000000991:S000000001",
            Slug = "fund-s000000001",
            SeriesId = filing.SeriesId,
            RegistrantCik = filing.RegistrantCik,
            SeriesName = "Selected fund",
            LatestNportFilingId = filing.Id,
        };
        DbContext.AddRange(filing, series);
        await DbContext.SaveChangesAsync();
        var tools = new FundDirectoryTools(
            new FundSeriesRepository(DbContext),
            new NportFilingRepository(DbContext),
            ErrorManager,
            NullLogger<FundDirectoryTools>()
        );

        var page = await tools.GetFundProfile(series.Slug);

        page.Should()
            .Contain("| Country | Notional |")
            .And.Contain("Swap on NASDAQ-100 Index, Example Bank")
            .And.Contain("| EUR 5,000.00 |")
            .And.Contain(NportContract.UnreadName)
            .And.Contain(NportContract.NotionalNote)
            .And.NotContain("Listed component")
            .And.NotContain("BBG000C6K6G9");
        (await tools.GetFundProfile(series.Slug, maxResults: 1))
            .Should()
            .NotContain("Notional", "a page without a contract keeps its columns");
        (await new NportFilingRepository(DbContext).GetContracts(filing))
            .Should()
            .ContainSingle()
            .Which.Value.Notional.Should()
            .Be(5000);
    }

    [Fact]
    public async Task ProfileShowsDebtTermsOnlyOnAPageThatStatesThemAndNamesUnreadRows()
    {
        var filing = Filing(4);
        filing.Holdings.Add(
            new NportHolding
            {
                Name = "Filed loan",
                AssetCategory = "LON",
                ValueUsd = 40,
                DebtSectionStated = true,
                DebtMaturityDate = DateOnly.MaxValue,
                DebtCouponKind = "No|ne",
                DebtAnnualizedRate = 5.1234567890123456789012345678m,
                DebtInDefault = true,
                DebtInterestPaidInKind = false,
            }
        );
        filing.Holdings.Add(
            new NportHolding
            {
                AssetCategory = "DE",
                ValueUsd = 30,
                DebtSectionStated = false,
                Derivatives =
                [
                    new NportDerivative
                    {
                        Category = "SWP",
                        CounterpartyName = "Example Bank",
                        ReferenceName = "NASDAQ-100 Index",
                        NotionalAmount = 5000,
                        NotionalCurrency = "EUR",
                    },
                ],
            }
        );
        filing.Holdings.Add(
            new NportHolding
            {
                Name = "Plain share",
                ValueUsd = 20,
                DebtSectionStated = false,
            }
        );
        filing.Holdings.Add(
            new NportHolding
            {
                Name = "Older row",
                AssetCategory = "DBT",
                ValueUsd = 10,
            }
        );
        var series = new FundSeries
        {
            IdentityKey = "rc:0000000991:S000000001",
            Slug = "fund-s000000001",
            SeriesId = filing.SeriesId,
            RegistrantCik = filing.RegistrantCik,
            SeriesName = "Selected fund",
            LatestNportFilingId = filing.Id,
        };
        DbContext.AddRange(filing, series);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var tools = new FundDirectoryTools(
            new FundSeriesRepository(DbContext),
            new NportFilingRepository(DbContext),
            ErrorManager,
            NullLogger<FundDirectoryTools>()
        );

        var whole = await tools.GetFundProfile(series.Slug);
        var share = await tools.GetFundProfile(series.Slug, maxResults: 1, offset: 2);
        var older = await tools.GetFundProfile(series.Slug, maxResults: 1, offset: 3);
        var mixed = await tools.GetFundProfile(series.Slug, maxResults: 2, offset: 2);

        whole
            .Should()
            .Contain("| Country | Notional | Debt terms |")
            .And.Contain(
                "| - | maturity 9999-12-31, coupon No\\|ne, annualized rate 5.1234567890123456789012345678%, default Y, arrears unknown, in kind N |"
            )
            .And.Contain("| EUR 5,000.00 | no debt section |")
            .And.Contain("| - | not read |")
            .And.Contain(NportContract.NotionalNote)
            .And.Contain(NportDebtTerms.Note)
            .And.Contain("not been read for 1 of the 4 rows shown");
        share
            .Should()
            .Contain("Plain share")
            .And.Contain("| Category | Country |")
            .And.Contain("Showing results 3-3 of 4")
            .And.NotContain("Debt terms")
            .And.NotContain("not been read");
        older
            .Should()
            .Contain("Older row")
            .And.NotContain("Debt terms")
            .And.Contain("not been read for any of the rows shown");
        var mixedRows = mixed.Split('\n');
        mixed.Should().Contain("| Category | Country | Debt terms |");
        mixedRows
            .Should()
            .ContainSingle(line => line.StartsWith("| Plain share |"))
            .Which.TrimEnd()
            .Should()
            .EndWith("| no debt section |");
        mixedRows
            .Should()
            .ContainSingle(line => line.StartsWith("| Older row |"))
            .Which.TrimEnd()
            .Should()
            .EndWith("| not read |");
        mixed.Should().Contain("not been read for 1 of the 2 rows shown");
    }

    [Fact]
    public async Task ProfileDistinguishesFuturesByTitleAndListsTopLevelCounterpartiesOnly()
    {
        var filing = Filing(3);
        filing.Holdings.Add(
            new NportHolding
            {
                Name = "CHICAGO BOARD OF TRADE",
                Title = "US 5YR NOTE (CBT) FUT DEC24 FVZ4",
                AssetCategory = "DIR",
                ValueUsd = 30,
                Derivatives =
                [
                    new NportDerivative
                    {
                        Category = "FUT",
                        PayoffProfile = "Long",
                        ReferenceName = "UST NOTES",
                        ReferenceTitle = "UST NOTES 0% 06/30/2040",
                        CounterpartyName = "CHICAGO BOARD OF TRADE",
                        ExpirationDate = new(2024, 12, 31),
                        NotionalAmount = 8_130_299.34m,
                        NotionalCurrency = "USD",
                    },
                ],
            }
        );
        filing.Holdings.Add(
            new NportHolding
            {
                Name = "CHICAGO BOARD OF TRADE",
                Title = "US 2YR NOTE (CBT) FUT DEC24 TUZ4",
                AssetCategory = "DIR",
                ValueUsd = 20,
                Derivatives =
                [
                    new NportDerivative
                    {
                        Category = "FUT",
                        PayoffProfile = "Short",
                        ReferenceName = "UST NOTES",
                        ReferenceTitle = "UST NOTES 0% 06/30/2040",
                        CounterpartyName = "CHICAGO BOARD OF TRADE",
                        ExpirationDate = new(2024, 12, 31),
                        NotionalAmount = -14_551_799.95m,
                        NotionalCurrency = "USD",
                    },
                ],
            }
        );
        filing.Holdings.Add(
            new NportHolding
            {
                AssetCategory = "DO",
                ValueUsd = 10,
                Derivatives =
                [
                    new NportDerivative
                    {
                        Ordinal = 0,
                        Part = NportDerivativePart.Contract,
                        Category = "OPT",
                        PutOrCall = "Put",
                        WrittenOrPurchased = "Written",
                        CounterpartyName = "First Bank",
                    },
                    new NportDerivative
                    {
                        Ordinal = 1,
                        Part = NportDerivativePart.Counterparty,
                        CounterpartyName = "Second Bank",
                    },
                    new NportDerivative
                    {
                        Ordinal = 2,
                        Part = NportDerivativePart.Underlying,
                        Category = "OTH",
                        Description = "Variance swap",
                        CounterpartyName = "Nested Bank",
                        NotionalAmount = 10.5m,
                        NotionalCurrency = "USD",
                    },
                    new NportDerivative
                    {
                        Ordinal = 3,
                        Part = NportDerivativePart.Counterparty,
                        CounterpartyName = "Second Nested Bank",
                    },
                    new NportDerivative
                    {
                        Ordinal = 4,
                        Part = NportDerivativePart.Notional,
                        NotionalAmount = 7m,
                        NotionalCurrency = "EUR",
                    },
                ],
            }
        );
        var series = new FundSeries
        {
            IdentityKey = "rc:0000000991:S000000001",
            Slug = "fund-s000000001",
            SeriesId = filing.SeriesId,
            RegistrantCik = filing.RegistrantCik,
            SeriesName = "Selected fund",
            LatestNportFilingId = filing.Id,
        };
        DbContext.AddRange(filing, series);
        await DbContext.SaveChangesAsync();
        var tools = new FundDirectoryTools(
            new FundSeriesRepository(DbContext),
            new NportFilingRepository(DbContext),
            ErrorManager,
            NullLogger<FundDirectoryTools>()
        );

        var page = await tools.GetFundProfile(series.Slug);

        page.Should()
            .Contain(
                "US 5YR NOTE (CBT) FUT DEC24 FVZ4: Long future on UST NOTES 0% 06/30/2040, CHICAGO BOARD OF TRADE, expires 2024-12-31"
            )
            .And.Contain(
                "US 2YR NOTE (CBT) FUT DEC24 TUZ4: Short future on UST NOTES 0% 06/30/2040, CHICAGO BOARD OF TRADE, expires 2024-12-31"
            )
            .And.Contain("Written put option on variance swap, First Bank, Second Bank")
            .And.NotContain("Nested Bank")
            .And.NotContain("EUR 7");
    }

    // Invesco KBW Property & Casualty Insurance ETF's rows of 2026-08-31: the two funds holding its
    // lending cash are labelled where they appear, and the total counts the one beyond the page.
    [Fact]
    public async Task ProfileLabelsLendingCollateralAndTotalsItOverTheWholeSchedule()
    {
        var filing = Filing(3);
        filing.Holdings.Add(Position("RLI Corp.", "EC", 4272356.11m, 1.505172926868m));
        filing.Holdings.Add(
            Position("Invesco Private Prime Fund", "STIV", 3861222.09m, 1.360328307111m, true)
        );
        filing.Holdings.Add(
            Position("Invesco Private Government Fund", "STIV", 1486717.33m, 0.523778125560m, true)
        );
        var series = new FundSeries
        {
            IdentityKey = "rc:0000000991:S000000001",
            Slug = "fund-s000000001",
            SeriesId = filing.SeriesId,
            RegistrantCik = filing.RegistrantCik,
            SeriesName = "Selected fund",
            LatestNportFilingId = filing.Id,
        };
        DbContext.AddRange(filing, series);
        await DbContext.SaveChangesAsync();
        var tools = new FundDirectoryTools(
            new FundSeriesRepository(DbContext),
            new NportFilingRepository(DbContext),
            ErrorManager,
            NullLogger<FundDirectoryTools>()
        );

        var result = await tools.GetFundProfile(series.Slug, maxResults: 2);

        result
            .Should()
            .Contain("| EC (equity-common) |")
            .And.Contain("| STIV (short-term investment vehicle), securities-lending collateral |")
            .And.NotContain("Invesco Private Government Fund")
            .And.Contain(
                "Securities-lending collateral: 2 rows, $5,347,939.42 (1.88% of net assets)."
            );
    }

    private static NportHolding Position(
        string name,
        string assetCategory,
        decimal value,
        decimal percent,
        bool collateral = false
    ) =>
        new()
        {
            Name = name,
            AssetCategory = assetCategory,
            ValueUsd = value,
            PercentValue = percent,
            LendingCashCollateralValue = collateral ? value : null,
        };

    [Fact]
    public async Task CanceledSnapshotPropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var repository = new NportFilingRepository(DbContext);

        Func<Task> read = () =>
            repository.GetPortfolioSnapshot(Guid.NewGuid(), 0, 10, cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private static NportFiling Filing(int? reported) =>
        new()
        {
            RegistrantCik = "0000000991",
            SeriesId = "S000000001",
            AccessionNumber = "selected",
            ReportPeriodDate = new(2026, 7, 31),
            FilingDate = new(2026, 8, 15),
            NetAssets = 1_000_000,
            ReportedHoldingCount = reported,
        };

    private sealed class ReadCounter : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public int ReadCount { get; private set; }

        public override ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command,
            DataReaderClosingEventData eventData,
            InterceptionResult result
        )
        {
            ReadCount = eventData.ReadCount;
            return base.DataReaderClosingAsync(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
