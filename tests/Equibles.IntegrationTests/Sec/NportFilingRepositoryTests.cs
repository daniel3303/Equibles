using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Sec;

public class NportFilingRepositoryTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly NportFilingRepository _repository;

    public NportFilingRepositoryTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new SecTestModuleConfiguration()
        );
        _repository = new NportFilingRepository(_dbContext);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    private static EquityIssuer CreateStock(string ticker = "VOO", string cik = "0000036405")
    {
        return Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            Cik: cik
        );
    }

    private static NportFiling CreateFiling(
        Guid commonStockId,
        string accessionNumber = "0000036405-24-000002",
        DateOnly? filingDate = null,
        string seriesName = "Vanguard 500 Index Fund",
        string seriesId = "S000002277"
    )
    {
        return new NportFiling
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = commonStockId,
            AccessionNumber = accessionNumber,
            FilingDate = filingDate ?? new DateOnly(2025, 1, 15),
            IsAmendment = false,
            RegistrantName = "VANGUARD INDEX FUNDS",
            SeriesName = seriesName,
            SeriesId = seriesId,
            SeriesLei = "5493007GHODQRGNTGS28",
            ReportPeriodDate = new DateOnly(2024, 12, 31),
            ReportPeriodEnd = new DateOnly(2025, 12, 31),
            TotalAssets = 1_200_000_000m,
            TotalLiabilities = 50_000_000m,
            NetAssets = 1_150_000_000m,
            IsFinalFiling = false,
        };
    }

    // A sweep-discovered filing: no tracked stock, registrant identified by CIK.
    private static NportFiling CreateTrustFiling(
        string registrantCik,
        string accessionNumber,
        DateOnly? filingDate = null,
        string seriesName = "Vanguard 500 Index Fund",
        string seriesId = "S000002277"
    )
    {
        var filing = CreateFiling(
            commonStockId: Guid.Empty,
            accessionNumber,
            filingDate,
            seriesName,
            seriesId
        );
        filing.EquityIssuerId = null;
        filing.RegistrantCik = registrantCik;
        return filing;
    }

    [Fact]
    public async Task GetByStock_ReturnsOnlyFilingsForThatStock()
    {
        EquityIssuer voo = CreateStock("VOO", "0000036405");
        EquityIssuer other = CreateStock("SPY", "0000884394");
        _dbContext.Set<EquityIssuer>().AddRange(voo, other);
        await _dbContext.SaveChangesAsync();

        _repository.Add(CreateFiling(voo.Id, "0000036405-24-000002"));
        _repository.Add(CreateFiling(voo.Id, "0000036405-23-000003"));
        _repository.Add(CreateFiling(other.Id, "0000884394-24-000001"));
        await _repository.SaveChanges();

        var result = await _repository.GetByIssuerId(voo.Id).ToListAsync();

        result.Should().HaveCount(2);
        result.Should().OnlyContain(f => f.EquityIssuerId == voo.Id);
    }

    [Fact]
    public async Task GetByAccessionNumber_ExistingAccession_ReturnsFiling()
    {
        EquityIssuer stock = CreateStock();
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();
        _repository.Add(CreateFiling(stock.Id, "0000036405-24-000002"));
        await _repository.SaveChanges();

        var result = await _repository
            .GetByAccessionNumber("0000036405-24-000002")
            .FirstOrDefaultAsync();

        result.Should().NotBeNull();
        result.SeriesName.Should().Be("Vanguard 500 Index Fund");
    }

    [Fact]
    public async Task GetByAccessionNumber_NonExistentAccession_ReturnsEmpty()
    {
        EquityIssuer stock = CreateStock();
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();
        _repository.Add(CreateFiling(stock.Id, "0000036405-24-000002"));
        await _repository.SaveChanges();

        var any = await _repository.GetByAccessionNumber("9999999999-99-999999").AnyAsync();

        any.Should().BeFalse();
    }

    [Fact]
    public async Task Add_FilingWithHoldings_PersistsChildRows()
    {
        EquityIssuer stock = CreateStock();
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var filing = CreateFiling(stock.Id);
        filing.Holdings.Add(
            new NportHolding
            {
                Name = "AT&T Inc",
                Title = "AT&T Inc",
                Cusip = "00206R102",
                Isin = "US00206R1023",
                Balance = 112500m,
                Units = "NS",
                Currency = "USD",
                ValueUsd = 1_794_375m,
                PercentValue = 0.49m,
                PayoffProfile = "Long",
                AssetCategory = "EC",
                IssuerCategory = "CORP",
                InvestmentCountry = "US",
            }
        );
        filing.Holdings.Add(
            new NportHolding
            {
                Name = "US Treasury Note",
                Balance = 5_000_000m,
                Units = "PA",
                Currency = "USD",
                ValueUsd = 4_900_000m,
                PercentValue = 4.26m,
                PayoffProfile = "Long",
                AssetCategory = "DBT",
                IssuerCategory = "UST",
            }
        );
        _repository.Add(filing);
        await _repository.SaveChanges();

        var loaded = await _repository
            .GetByAccessionNumber(filing.AccessionNumber)
            .Include(f => f.Holdings)
            .FirstAsync();

        loaded.Holdings.Should().HaveCount(2);
        loaded
            .Holdings.Should()
            .Contain(h =>
                h.Name == "AT&T Inc" && h.Cusip == "00206R102" && h.AssetCategory == "EC"
            );
    }

    [Fact]
    public async Task GetLatestPerSeries_ReturnsTheNewestReportPerSeries()
    {
        EquityIssuer stock = CreateStock();
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var older = CreateFiling(stock.Id, "0000036405-24-000001", new DateOnly(2024, 11, 20));
        older.ReportPeriodDate = new DateOnly(2024, 10, 31);
        var newest = CreateFiling(stock.Id, "0000036405-25-000002", new DateOnly(2025, 1, 15));
        newest.ReportPeriodDate = new DateOnly(2024, 12, 31);
        var otherSeries = CreateFiling(
            stock.Id,
            "0000036405-25-000003",
            new DateOnly(2025, 1, 15),
            "Vanguard Growth Index Fund",
            "S000002278"
        );
        otherSeries.ReportPeriodDate = new DateOnly(2024, 12, 31);
        var belowFloor = CreateFiling(
            stock.Id,
            "0000036405-23-000004",
            new DateOnly(2023, 1, 15),
            "Vanguard Stale Fund",
            "S000002279"
        );
        belowFloor.ReportPeriodDate = new DateOnly(2022, 12, 31);
        _repository.Add(older);
        _repository.Add(newest);
        _repository.Add(otherSeries);
        _repository.Add(belowFloor);
        await _repository.SaveChanges();

        var result = await _repository.GetLatestPerSeries(new DateOnly(2024, 1, 1)).ToListAsync();

        result.Should().HaveCount(2);
        result.Select(f => f.Id).Should().BeEquivalentTo([newest.Id, otherSeries.Id]);
    }

    // A listed closed-end fund files with no series id, and its name text drifts across filings
    // ("Inc" vs "Inc.", stray spaces, a legal rename). All such filings are the registrant's
    // single fund, so only the newest report may surface — name variants must never each freeze
    // their own stale "latest".
    [Fact]
    public async Task GetLatestPerSeries_IdlessNameVariants_CollapseToTheNewestReport()
    {
        EquityIssuer stock = CreateStock("CLM", "0000814083");
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var renamed = CreateFiling(
            stock.Id,
            "0001752724-21-000001",
            new DateOnly(2021, 8, 20),
            "Cornerstone Strategic Value Fund, Inc.",
            seriesId: null
        );
        renamed.ReportPeriodDate = new DateOnly(2021, 6, 30);
        var straySpace = CreateFiling(
            stock.Id,
            "0001752724-25-000002",
            new DateOnly(2025, 8, 22),
            "Cornerstone Strategic Investment Fund , Inc",
            seriesId: null
        );
        straySpace.ReportPeriodDate = new DateOnly(2025, 6, 30);
        var newest = CreateFiling(
            stock.Id,
            "0000910472-26-000003",
            new DateOnly(2026, 5, 21),
            "Cornerstone Strategic Investment Fund, Inc.",
            seriesId: null
        );
        newest.ReportPeriodDate = new DateOnly(2026, 3, 31);
        _repository.Add(renamed);
        _repository.Add(straySpace);
        _repository.Add(newest);
        await _repository.SaveChanges();

        var result = await _repository.GetLatestPerSeries(DateOnly.MinValue).ToListAsync();

        result.Should().ContainSingle().Which.Id.Should().Be(newest.Id);
    }

    // Some funds report their series id only on part of their filings. An id-less report is the
    // registrant's single fund, so a newer id-carrying report of the same stock supersedes it —
    // otherwise the fund's pre-id era would survive as a second, stale "series".
    [Fact]
    public async Task GetLatestPerSeries_IdlessOlderReport_SupersededByNewerIdCarryingReport()
    {
        EquityIssuer stock = CreateStock("FMN", "0001212422");
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var idless = CreateFiling(
            stock.Id,
            "0001623632-21-000001",
            new DateOnly(2021, 7, 28),
            "Federated Premier Municipal Income Fund",
            seriesId: null
        );
        idless.ReportPeriodDate = new DateOnly(2021, 5, 31);
        var idCarrying = CreateFiling(
            stock.Id,
            "0001623632-26-000002",
            new DateOnly(2026, 1, 28),
            "Federated Hermes Premier Municipal Income Fund",
            "S000011351"
        );
        idCarrying.ReportPeriodDate = new DateOnly(2025, 11, 30);
        _repository.Add(idless);
        _repository.Add(idCarrying);
        await _repository.SaveChanges();

        var result = await _repository.GetLatestPerSeries(DateOnly.MinValue).ToListAsync();

        result.Should().ContainSingle().Which.Id.Should().Be(idCarrying.Id);
    }

    // Two filings carrying different non-empty series ids are genuinely different series of the
    // same registrant — a shared or similar name must not collapse them.
    [Fact]
    public async Task GetLatestPerSeries_DistinctSeriesIdsWithSameName_BothSurvive()
    {
        EquityIssuer stock = CreateStock();
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var seriesA = CreateFiling(
            stock.Id,
            "0000036405-26-000001",
            new DateOnly(2026, 1, 15),
            "Vanguard Index Fund",
            "S000002277"
        );
        seriesA.ReportPeriodDate = new DateOnly(2025, 12, 31);
        var seriesB = CreateFiling(
            stock.Id,
            "0000036405-26-000002",
            new DateOnly(2026, 2, 15),
            "Vanguard Index Fund",
            "S000002278"
        );
        seriesB.ReportPeriodDate = new DateOnly(2026, 1, 31);
        _repository.Add(seriesA);
        _repository.Add(seriesB);
        await _repository.SaveChanges();

        var result = await _repository.GetLatestPerSeries(DateOnly.MinValue).ToListAsync();

        result.Should().HaveCount(2);
        result.Select(f => f.Id).Should().BeEquivalentTo([seriesA.Id, seriesB.Id]);
    }

    [Fact]
    public async Task GetHoldingsByCusip_ReturnsOnlyRowsCarryingThatCusip()
    {
        EquityIssuer stock = CreateStock();
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();
        var filing = CreateFiling(stock.Id);
        filing.Holdings.Add(
            new NportHolding
            {
                Name = "APPLE INC",
                Cusip = "037833100",
                Balance = 100m,
                Units = "NS",
                Currency = "USD",
                ValueUsd = 25_000m,
                PercentValue = 2.17m,
                PayoffProfile = "Long",
                AssetCategory = "EC",
                IssuerCategory = "CORP",
            }
        );
        filing.Holdings.Add(
            new NportHolding
            {
                Name = "MICROSOFT CORP",
                Cusip = "594918104",
                Balance = 50m,
                Units = "NS",
                Currency = "USD",
                ValueUsd = 21_000m,
                PercentValue = 1.83m,
                PayoffProfile = "Long",
                AssetCategory = "EC",
                IssuerCategory = "CORP",
            }
        );
        _repository.Add(filing);
        await _repository.SaveChanges();

        var result = await _repository.GetHoldingsByCusip("037833100").ToListAsync();

        result.Should().ContainSingle().Which.Name.Should().Be("APPLE INC");
    }

    // Sweep-discovered filings carry no CommonStockId; their series is scoped by registrant CIK.
    // Only the newest report of a trust series may surface, exactly as for tracked stocks.
    [Fact]
    public async Task GetLatestPerSeries_TrustOnlyFilings_ScopedByRegistrantCikNewestWins()
    {
        var older = CreateTrustFiling("36405", "0000036405-24-000001", new DateOnly(2024, 11, 20));
        older.ReportPeriodDate = new DateOnly(2024, 10, 31);
        var newest = CreateTrustFiling("36405", "0000036405-25-000002", new DateOnly(2025, 1, 15));
        newest.ReportPeriodDate = new DateOnly(2024, 12, 31);
        _repository.Add(older);
        _repository.Add(newest);
        await _repository.SaveChanges();

        var result = await _repository.GetLatestPerSeries(DateOnly.MinValue).ToListAsync();

        result.Should().ContainSingle().Which.Id.Should().Be(newest.Id);
    }

    [Fact]
    public async Task GetLatestPerSeries_SameSecSeriesAcrossPopulations_NewestWinsOnce()
    {
        EquityIssuer stock = CreateStock("AAXJ", "0001100663");
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var tracked = CreateFiling(
            stock.Id,
            "0001100663-25-000001",
            new DateOnly(2025, 1, 15),
            "iShares Russell 2000 ETF",
            "S000002277"
        );
        tracked.ReportPeriodDate = new DateOnly(2024, 12, 31);
        var swept = CreateTrustFiling(
            "1100663",
            "0001100663-25-000002",
            new DateOnly(2025, 2, 15),
            "iShares Russell 2000 ETF",
            "S000002277"
        );
        swept.ReportPeriodDate = new DateOnly(2025, 1, 31);
        _repository.Add(tracked);
        _repository.Add(swept);
        await _repository.SaveChanges();

        var result = await _repository.GetLatestPerSeries(DateOnly.MinValue).ToListAsync();

        result.Should().ContainSingle().Which.Id.Should().Be(swept.Id);
    }

    [Fact]
    public async Task GetLatestPerSeries_SameCrossPopulationPeriod_LatestFilingDateWins()
    {
        EquityIssuer stock = CreateStock("AAXJ", "0001100663");
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var tracked = CreateFiling(
            stock.Id,
            "0001100663-25-000001",
            new DateOnly(2025, 1, 15),
            "iShares Russell 2000 ETF",
            "S000002277"
        );
        tracked.ReportPeriodDate = new DateOnly(2024, 12, 31);
        var swept = CreateTrustFiling(
            "1100663",
            "0001100663-25-000002",
            new DateOnly(2025, 2, 15),
            "iShares Russell 2000 ETF",
            "S000002277"
        );
        swept.ReportPeriodDate = tracked.ReportPeriodDate;
        _repository.Add(tracked);
        _repository.Add(swept);
        await _repository.SaveChanges();

        var result = await _repository.GetLatestPerSeries(DateOnly.MinValue).ToListAsync();

        result.Should().ContainSingle().Which.Id.Should().Be(swept.Id);
    }

    [Fact]
    public async Task GetLatestPerSeries_SameCrossPopulationDates_HighestAccessionWins()
    {
        EquityIssuer stock = CreateStock("AAXJ", "0001100663");
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var tracked = CreateFiling(
            stock.Id,
            "0001100663-25-000001",
            new DateOnly(2025, 1, 15),
            "iShares Russell 2000 ETF",
            "S000002277"
        );
        tracked.ReportPeriodDate = new DateOnly(2024, 12, 31);
        var swept = CreateTrustFiling(
            "1100663",
            "0001100663-25-000002",
            tracked.FilingDate,
            "iShares Russell 2000 ETF",
            "S000002277"
        );
        swept.ReportPeriodDate = tracked.ReportPeriodDate;
        _repository.Add(tracked);
        _repository.Add(swept);
        await _repository.SaveChanges();

        var result = await _repository.GetLatestPerSeries(DateOnly.MinValue).ToListAsync();

        result.Should().ContainSingle().Which.Id.Should().Be(swept.Id);
    }

    // Two id-less trust filings from different registrants are different funds — registrant CIK,
    // not a shared null CommonStockId, must keep them apart (otherwise every trust-only id-less
    // filing would collapse into one).
    [Fact]
    public async Task GetLatestPerSeries_IdlessTrustFilingsDifferentRegistrants_BothSurvive()
    {
        var fundA = CreateTrustFiling(
            "111111",
            "0001111111-26-000001",
            new DateOnly(2026, 1, 15),
            "Cohen Closed-End Fund",
            seriesId: null
        );
        fundA.ReportPeriodDate = new DateOnly(2025, 12, 31);
        var fundB = CreateTrustFiling(
            "222222",
            "0002222222-26-000002",
            new DateOnly(2026, 2, 15),
            "Clough Closed-End Fund",
            seriesId: null
        );
        fundB.ReportPeriodDate = new DateOnly(2026, 1, 31);
        _repository.Add(fundA);
        _repository.Add(fundB);
        await _repository.SaveChanges();

        var result = await _repository.GetLatestPerSeries(DateOnly.MinValue).ToListAsync();

        result.Should().HaveCount(2);
        result.Select(f => f.Id).Should().BeEquivalentTo([fundA.Id, fundB.Id]);
    }

    [Fact]
    public async Task GetByRegistrantCikAndSeries_KnownSeries_ReturnsIt()
    {
        _repository.Add(CreateTrustFiling("36405", "0000036405-25-000002"));
        await _repository.SaveChanges();

        var known = await _repository.GetByRegistrantCikAndSeries("36405", "S000002277").AnyAsync();
        var unknownSeries = await _repository
            .GetByRegistrantCikAndSeries("36405", "S999999999")
            .AnyAsync();
        var unknownRegistrant = await _repository
            .GetByRegistrantCikAndSeries("99999", "S000002277")
            .AnyAsync();

        known.Should().BeTrue();
        unknownSeries.Should().BeFalse();
        unknownRegistrant.Should().BeFalse();
    }

    [Fact]
    public async Task GetSeriesFilings_TrackedFund_ReturnsOnlyThatStocksSeries()
    {
        EquityIssuer voo = CreateStock("VOO", "0000036405");
        EquityIssuer spy = CreateStock("SPY", "0000884394");
        _dbContext.Set<EquityIssuer>().AddRange(voo, spy);
        await _dbContext.SaveChangesAsync();

        _repository.Add(CreateFiling(voo.Id, "0000036405-24-000001"));
        _repository.Add(CreateFiling(voo.Id, "0000036405-25-000002"));
        _repository.Add(CreateFiling(spy.Id, "0000884394-24-000001", seriesId: "S000009999"));
        await _repository.SaveChanges();

        var result = await _repository
            .GetSeriesFilings(voo.Id, registrantCik: null, "S000002277")
            .ToListAsync();

        result.Should().HaveCount(2);
        result.Should().OnlyContain(f => f.EquityIssuerId == voo.Id);
    }

    [Fact]
    public async Task GetSeriesFilings_TrustSeries_ScopedByRegistrantAndSeries()
    {
        _repository.Add(CreateTrustFiling("36405", "0000036405-25-000001", seriesId: "S000002277"));
        _repository.Add(CreateTrustFiling("36405", "0000036405-25-000002", seriesId: "S000009999"));
        await _repository.SaveChanges();

        var result = await _repository
            .GetSeriesFilings(commonStockId: null, "36405", "S000002277")
            .ToListAsync();

        result.Should().ContainSingle().Which.SeriesId.Should().Be("S000002277");
    }

    // A series first discovered through its trust and later crawled through a tracked stock keeps both sets of reports,
    // while an id-less fund stays with its own registrant.
    [Fact]
    public async Task GetSeriesFilings_SeriesUnderTwoRegistrants_ReturnsEveryReport()
    {
        EquityIssuer voo = CreateStock("VOO", "0000036405");
        _dbContext.Set<EquityIssuer>().Add(voo);
        await _dbContext.SaveChangesAsync();
        _repository.Add(CreateTrustFiling("36405", "0000036405-23-000001", seriesId: "S000002277"));
        _repository.Add(CreateFiling(voo.Id, "0000036405-25-000002"));
        _repository.Add(CreateTrustFiling("36405", "0000036405-25-000003", seriesId: ""));
        _repository.Add(CreateTrustFiling("99999", "0000099999-25-000004", seriesId: ""));
        await _repository.SaveChanges();

        var series = await _repository
            .GetSeriesFilings(voo.Id, registrantCik: null, "S000002277")
            .ToListAsync();
        var idless = await _repository
            .GetSeriesFilings(commonStockId: null, "36405", seriesId: "")
            .ToListAsync();

        series
            .Select(f => f.AccessionNumber)
            .Should()
            .BeEquivalentTo("0000036405-23-000001", "0000036405-25-000002");
        idless.Should().ContainSingle().Which.AccessionNumber.Should().Be("0000036405-25-000003");
    }

    // A period's amendment or re-file must collapse to the single newest filing, so a fund's
    // history and current portfolio never double-count a restated month.
    [Fact]
    public async Task GetSeriesReportsByPeriod_CollapsesAmendmentsToTheLatestFilingPerPeriod()
    {
        EquityIssuer stock = CreateStock();
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var q1Original = CreateFiling(stock.Id, "0000036405-25-000001", new DateOnly(2025, 2, 10));
        q1Original.ReportPeriodDate = new DateOnly(2025, 1, 31);
        var q1Amendment = CreateFiling(stock.Id, "0000036405-25-000002", new DateOnly(2025, 3, 15));
        q1Amendment.ReportPeriodDate = new DateOnly(2025, 1, 31);
        var q2 = CreateFiling(stock.Id, "0000036405-25-000003", new DateOnly(2025, 3, 12));
        q2.ReportPeriodDate = new DateOnly(2025, 2, 28);
        var belowFloor = CreateFiling(stock.Id, "0000036405-24-000004", new DateOnly(2024, 12, 10));
        belowFloor.ReportPeriodDate = new DateOnly(2024, 11, 30);
        _repository.Add(q1Original);
        _repository.Add(q1Amendment);
        _repository.Add(q2);
        _repository.Add(belowFloor);
        await _repository.SaveChanges();

        var result = await _repository
            .GetSeriesReportsByPeriod(stock.Id, null, "S000002277", new DateOnly(2025, 1, 1))
            .ToListAsync();

        result.Should().HaveCount(2, "one report per period above the floor");
        result
            .Should()
            .ContainSingle(f => f.ReportPeriodDate == new DateOnly(2025, 1, 31))
            .Which.Id.Should()
            .Be(q1Amendment.Id, "the later-filed amendment wins its period");
        result.Select(f => f.Id).Should().NotContain(belowFloor.Id);
    }
}
