using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Sec;

public class FormDFilingRepositoryTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly FormDFilingRepository _repository;

    public FormDFilingRepositoryTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new SecTestModuleConfiguration()
        );
        _repository = new FormDFilingRepository(_dbContext);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    private static EquityIssuer CreateStock(string ticker = "AAPL", string cik = "0000320193")
    {
        return Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            Cik: cik
        );
    }

    private static FormDFiling CreateFiling(
        Guid commonStockId,
        string accessionNumber = "0002058722-25-000001",
        DateOnly? filingDate = null,
        string entityName = "AJ BOULDER FUND LLC"
    )
    {
        return new FormDFiling
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = commonStockId,
            AccessionNumber = accessionNumber,
            FilingDate = filingDate ?? new DateOnly(2025, 2, 28),
            IsAmendment = false,
            EntityName = entityName,
            EntityType = "Limited Liability Company",
            JurisdictionOfInc = "DELAWARE",
            YearOfIncorporation = 2024,
            IndustryGroup = "Pooled Investment Fund",
            FederalExemptions = "06b, 3C, 3C.7",
            TotalOfferingAmount = null,
            IsOfferingAmountIndefinite = true,
            TotalAmountSold = 0,
            TotalRemaining = null,
            IsRemainingIndefinite = true,
            MinimumInvestmentAccepted = 0,
            HasNonAccreditedInvestors = false,
            TotalNumberAlreadyInvested = 0,
        };
    }

    [Fact]
    public async Task GetByStock_ReturnsOnlyFilingsForThatStock()
    {
        EquityIssuer apple = CreateStock("AAPL", "0000320193");
        EquityIssuer microsoft = CreateStock("MSFT", "0000789019");
        _dbContext.Set<EquityIssuer>().AddRange(apple, microsoft);
        await _dbContext.SaveChangesAsync();

        _repository.Add(CreateFiling(apple.Id, "0002058722-25-000001"));
        _repository.Add(CreateFiling(apple.Id, "0002058722-25-000002"));
        _repository.Add(CreateFiling(microsoft.Id, "0001950047-25-004044"));
        await _repository.SaveChanges();

        var result = await _repository.GetByIssuerId((apple).Id).ToListAsync();

        result.Should().HaveCount(2);
        result.Should().OnlyContain(f => f.EquityIssuerId == apple.Id);
    }

    [Fact]
    public async Task GetByAccessionNumber_ExistingAccession_ReturnsFiling()
    {
        EquityIssuer stock = CreateStock();
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();
        _repository.Add(CreateFiling(stock.Id, "0002058722-25-000001"));
        await _repository.SaveChanges();

        var result = await _repository
            .GetByAccessionNumber("0002058722-25-000001")
            .FirstOrDefaultAsync();

        result.Should().NotBeNull();
        result.EntityName.Should().Be("AJ BOULDER FUND LLC");
    }

    [Fact]
    public async Task GetByAccessionNumber_NonExistentAccession_ReturnsEmpty()
    {
        EquityIssuer stock = CreateStock();
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();
        _repository.Add(CreateFiling(stock.Id, "0002058722-25-000001"));
        await _repository.SaveChanges();

        var any = await _repository.GetByAccessionNumber("9999999999-99-999999").AnyAsync();

        any.Should().BeFalse();
    }

    [Fact]
    public async Task GetLatestNotices_ServesTheNoticeStagingFlagged_OnePerFileNumber()
    {
        EquityIssuer stock = CreateStock();
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        // The backfill walks newest first, so the D/A is stored before the D it amends.
        var amendment = CreateFiling(stock.Id, "0001-25-2", filingDate: new DateOnly(2025, 5, 27));
        amendment.FileNumber = "021-100001";
        var original = CreateFiling(stock.Id, "0001-25-1", filingDate: new DateOnly(2025, 1, 1));
        original.FileNumber = "021-100001";
        // A notice whose file number is not yet read stands apart, as does a private filer's.
        var unread = CreateFiling(stock.Id, "0001-25-3", filingDate: new DateOnly(2025, 3, 1));
        var privateFiler = CreateFiling(
            stock.Id,
            "0002-25-1",
            filingDate: new DateOnly(2025, 4, 1)
        );
        privateFiler.EquityIssuerId = null;
        privateFiler.FilerCik = "0002166715";
        privateFiler.FileNumber = "021-606990";
        foreach (var notice in new[] { amendment, original, unread, privateFiler })
        {
            await OfferingNoticeChain.Stage(_repository, notice, CancellationToken.None);
            _repository.Add(notice);
            await _repository.SaveChanges();
        }

        (await LatestAccessions()).Should().BeEquivalentTo(["0001-25-2", "0001-25-3", "0002-25-1"]);

        // A second D/A filed the same day takes the flag by its higher accession number.
        var sameDay = CreateFiling(stock.Id, "0001-25-4", filingDate: new DateOnly(2025, 5, 27));
        sameDay.FileNumber = "021-100001";
        await OfferingNoticeChain.Stage(_repository, sameDay, CancellationToken.None);
        _repository.Add(sameDay);
        await _repository.SaveChanges();

        (await LatestAccessions()).Should().BeEquivalentTo(["0001-25-4", "0001-25-3", "0002-25-1"]);
        (await _repository.GetByFilerCik("2166715").CountAsync()).Should().Be(1);
        (await _repository.GetByIssuerId(stock.Id).CountAsync()).Should().Be(4);
    }

    private Task<List<string>> LatestAccessions() =>
        _repository.GetLatestNotices().Select(f => f.AccessionNumber).ToListAsync();

    [Fact]
    public async Task Add_FilingWithRelatedPersons_PersistsChildRows()
    {
        EquityIssuer stock = CreateStock();
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var filing = CreateFiling(stock.Id);
        filing.RelatedPersons.Add(
            new FormDRelatedPerson
            {
                Name = "BENJAMIN WEPRIN",
                Relationships = "Executive Officer, Promoter",
            }
        );
        _repository.Add(filing);
        await _repository.SaveChanges();

        var loaded = await _repository
            .GetByAccessionNumber(filing.AccessionNumber)
            .Include(f => f.RelatedPersons)
            .FirstAsync();

        loaded.RelatedPersons.Should().ContainSingle();
        loaded.RelatedPersons[0].Name.Should().Be("BENJAMIN WEPRIN");
        loaded.RelatedPersons[0].Relationships.Should().Be("Executive Officer, Promoter");
    }
}
