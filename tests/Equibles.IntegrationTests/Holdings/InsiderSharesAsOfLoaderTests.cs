using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.HostedService.Services.Signals;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings.Models;
using Equibles.IntegrationTests.Helpers;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Insiders' shares as of a quarter end, read on the production context shape (Postgres with
/// lazy-loading proxies): each insider's newest filing known by the date counts at its closing
/// balance, a stale insider and a 13F filer do not, and the signers and notes stored on a filing
/// join two insiders' reports of one holding.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InsiderSharesAsOfLoaderTests : IAsyncLifetime
{
    private static readonly DateOnly Quarter = new(2026, 3, 31);

    private readonly ParadeDbFixture _fixture;
    private EquityIssuer _issuer;

    public InsiderSharesAsOfLoaderTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        await using var seed = _fixture.CreateDbContext();
        _issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "NVDA", Name: "NVIDIA Corp");
        var chief = Owner("0001197649");
        var stale = Owner("0001000001");
        var fund = Owner("0000315066");
        seed.AddRange(_issuer, chief, stale, fund);
        seed.AddRange(
            // The newest filing by the quarter end closes the count; the later one is after it.
            Row(chief, new DateOnly(2025, 6, 2), "0001197649-25-000001", ownedAfter: 900_000),
            Row(chief, new DateOnly(2026, 2, 10), "0001197649-26-000001", ownedAfter: 1_000_000),
            Row(chief, new DateOnly(2026, 4, 15), "0001197649-26-000002", ownedAfter: 1_200_000),
            // Traded inside the quarter, filed after it: not known on its last day.
            Row(chief, new DateOnly(2026, 3, 30), "0001197649-26-000003", ownedAfter: 1_100_000),
            // Silent for more than two years before the quarter end.
            Row(stale, new DateOnly(2023, 12, 1), "0001000001-23-000001", ownedAfter: 50_000),
            // An insider that files 13F books is an institution, not float.
            Row(fund, new DateOnly(2026, 1, 20), "0000315066-26-000001", ownedAfter: 7_000)
        );
        await seed.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Load_CountsEachInsidersNewestFilingByTheQuarterEnd()
    {
        await using var context = _fixture.CreateDbContext();

        var shares = await InsiderSharesAsOfLoader.Load(
            context,
            Quarter,
            [_issuer.Id],
            new Dictionary<string, string> { ["315066"] = "Owner 0000315066" },
            new Dictionary<Guid, List<Equibles.CorporateActions.Data.Models.StockSplit>>(),
            CancellationToken.None
        );

        shares
            .Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be(new InsiderHoldingsCount(1_000_000, 1_000_000));
    }

    [Fact]
    public async Task Load_StoredSignersAndNotesNameTheHolder_CountsTheBlockOnce()
    {
        await using (var seed = _fixture.CreateDbContext())
        {
            var fund = Owner("0002048403");
            var manager = Owner("0001512762");
            seed.AddRange(fund, manager);
            var reported = Row(
                manager,
                new DateOnly(2026, 2, 2),
                "0001512762-26-000001",
                ownedAfter: 5_000_000
            );
            reported.OwnershipNature = OwnershipNature.Indirect;
            reported.NatureOfOwnership = "See footnote";
            reported.OwnershipNatureFootnoteIds = ["F1"];
            seed.AddRange(
                Row(fund, new DateOnly(2026, 2, 2), "0002048403-26-000001", ownedAfter: 5_000_000),
                reported,
                new InsiderFiling
                {
                    AccessionNumber = "0001512762-26-000001",
                    ReportingOwners =
                    [
                        new InsiderFilingOwner { Cik = "1512762", Name = "Invus Global" },
                        new InsiderFilingOwner
                        {
                            Cik = "2048403",
                            Name = "Artal Participations SA",
                        },
                    ],
                    HoldingNotes = new Dictionary<string, string>
                    {
                        ["F1"] = "Directly held by Artal Participations S.A.",
                    },
                }
            );
            await seed.SaveChangesAsync();
        }
        await using var context = _fixture.CreateDbContext();

        var shares = await InsiderSharesAsOfLoader.Load(
            context,
            Quarter,
            [_issuer.Id],
            new Dictionary<string, string> { ["315066"] = "Owner 0000315066" },
            new Dictionary<Guid, List<Equibles.CorporateActions.Data.Models.StockSplit>>(),
            CancellationToken.None
        );

        shares[_issuer.Id].Should().Be(new InsiderHoldingsCount(6_000_000, 6_000_000));
    }

    [Theory]
    [InlineData("Fund Advisers LLC", 1_000_000)]
    // The issuer files 13F too, and its own name in a note makes it no one's adviser.
    [InlineData("NVIDIA Corp", 6_000_000)]
    public async Task Load_ANoteNamesTheBlocksManager_DoubtsItUnlessItIsTheIssuer(
        string manager,
        long lowest
    )
    {
        await using (var seed = _fixture.CreateDbContext())
        {
            var director = Owner("0001512762");
            seed.Add(director);
            var reported = Row(
                director,
                new DateOnly(2026, 2, 2),
                "0001512762-26-000001",
                ownedAfter: 5_000_000
            );
            reported.OwnershipNature = OwnershipNature.Indirect;
            reported.NatureOfOwnership = "See footnote";
            reported.OwnershipNatureFootnoteIds = ["F1"];
            seed.AddRange(
                reported,
                new InsiderFiling
                {
                    AccessionNumber = "0001512762-26-000001",
                    ReportingOwners =
                    [
                        new InsiderFilingOwner { Cik = "1512762", Name = "Doe Jane" },
                    ],
                    HoldingNotes = new Dictionary<string, string>
                    {
                        ["F1"] = $"Held by funds managed by {manager}.",
                    },
                }
            );
            await seed.SaveChangesAsync();
        }
        await using var context = _fixture.CreateDbContext();

        var shares = await InsiderSharesAsOfLoader.Load(
            context,
            Quarter,
            [_issuer.Id],
            new Dictionary<string, string>
            {
                ["315066"] = "Owner 0000315066",
                ["777"] = "Fund Advisers, L.L.C.",
                ["1045810"] = "NVIDIA CORP",
            },
            new Dictionary<Guid, List<Equibles.CorporateActions.Data.Models.StockSplit>>(),
            CancellationToken.None
        );

        shares[_issuer.Id].Should().Be(new InsiderHoldingsCount(6_000_000, lowest));
    }

    private static InsiderOwner Owner(string cik) =>
        new()
        {
            OwnerCik = cik,
            Name = $"Owner {cik}",
            City = "Santa Clara",
            StateOrCountry = "CA",
            IsOfficer = true,
        };

    private InsiderTransaction Row(
        InsiderOwner owner,
        DateOnly date,
        string accession,
        long ownedAfter
    ) =>
        new()
        {
            EquityIssuerId = _issuer.Id,
            InsiderOwnerId = owner.Id,
            FilingDate = date.AddDays(2),
            TransactionDate = date,
            TransactionCode = TransactionCode.Purchase,
            Shares = 1_000,
            PricePerShare = 100m,
            AcquiredDisposed = AcquiredDisposed.Acquired,
            SharesOwnedAfter = ownedAfter,
            OwnershipNature = OwnershipNature.Direct,
            SecurityTitle = "Common Stock",
            SecurityKind = InsiderSecurityKind.NonDerivative,
            AccessionNumber = accession,
            FilingForm = InsiderOwnershipForm.Form4,
        };
}
