using Equibles.Cftc.Data.Models;
using Equibles.Cftc.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Cftc;

/// <summary>
/// Pins <see cref="CftcContractRepository.Search"/>: the production query lowercases
/// both sides and matches against EITHER MarketCode OR MarketName. Two regression
/// surfaces — (a) dropping the MarketCode branch (users typing "ES" for the S&amp;P
/// E-Mini futures contract would only match if the name happened to contain "es"),
/// and (b) reverting to case-sensitive Contains (the web search box passes literal
/// user casing).
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CftcContractRepositorySearchTests : ParadeDbMcpTestBase
{
    public CftcContractRepositorySearchTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Search_LowercaseQueryMatchesMarketCodeOnly_ReturnsContractViaMarketCodeBranch()
    {
        // Two contracts. The query "13874" matches only the first one's MarketCode.
        // The second contract's MarketName is "Crude Oil" — chosen so it cannot
        // accidentally match "13874" via the MarketName branch.
        DbContext.Add(
            new CftcContract
            {
                MarketCode = "13874+",
                MarketName = "E-MINI S&P 500",
                Category = CftcContractCategory.EquityIndices,
            }
        );
        DbContext.Add(
            new CftcContract
            {
                MarketCode = "06765A",
                MarketName = "Crude Oil",
                Category = CftcContractCategory.Energy,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var sut = new CftcContractRepository(verify);

        var results = await sut.Search("13874").AsNoTracking().ToListAsync();

        results.Should().ContainSingle();
        results[0].MarketCode.Should().Be("13874+");
    }

    [Theory]
    [InlineData("ES")]
    [InlineData("S&P 500")]
    [InlineData("S&P500")]
    [InlineData("e mini s p")]
    public async Task Search_StandardContractVocabulary_ResolvesCuratedMarketCode(string query)
    {
        DbContext.AddRange(
            new CftcContract
            {
                MarketCode = "13874A",
                MarketName = "E-mini S&P 500 (CME)",
                Category = CftcContractCategory.EquityIndices,
            },
            new CftcContract
            {
                MarketCode = "ZZES",
                MarketName = "Treasury Notes",
                Category = CftcContractCategory.InterestRates,
            },
            new CftcContract
            {
                MarketCode = "DSTRCT",
                MarketName = "E-mini S&P 500 Notes",
                Category = CftcContractCategory.EquityIndices,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var results = await new CftcContractRepository(verify)
            .Search(query)
            .AsNoTracking()
            .ToListAsync();

        results.Should().ContainSingle().Which.MarketCode.Should().Be("13874A");
    }

    // CFTC names the Treasury contracts "T-Notes" and "T-Bonds", so the word a user types
    // matched no market name.
    [Theory]
    [InlineData("treasury")]
    [InlineData("Treasuries")]
    public async Task Search_TreasuryFamilyWord_ReturnsEveryTreasuryContract(string query)
    {
        DbContext.AddRange(
            new CftcContract
            {
                MarketCode = "043602",
                MarketName = "10-Year T-Notes (CBOT)",
                Category = CftcContractCategory.InterestRates,
            },
            new CftcContract
            {
                MarketCode = "020601",
                MarketName = "30-Year T-Bonds (CBOT)",
                Category = CftcContractCategory.InterestRates,
            },
            new CftcContract
            {
                MarketCode = "088691",
                MarketName = "Gold (COMEX)",
                Category = CftcContractCategory.Metals,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var results = await new CftcContractRepository(verify)
            .Search(query)
            .AsNoTracking()
            .ToListAsync();

        results.Select(c => c.MarketCode).Should().BeEquivalentTo(["043602", "020601"]);
    }

    [Fact]
    public async Task Search_ExactStoredCode_OutranksVerifiedAlias()
    {
        DbContext.AddRange(
            new CftcContract
            {
                MarketCode = "ES",
                MarketName = "Exact stored ES contract",
                Category = CftcContractCategory.Other,
            },
            new CftcContract
            {
                MarketCode = "13874A",
                MarketName = "E-mini S&P 500 (CME)",
                Category = CftcContractCategory.EquityIndices,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var results = await new CftcContractRepository(verify)
            .Search("ES")
            .AsNoTracking()
            .ToListAsync();

        results.Should().ContainSingle().Which.MarketCode.Should().Be("ES");
    }

    [Fact]
    public async Task Search_NoAllTokenMatch_BroadensToAnyToken()
    {
        DbContext.AddRange(
            new CftcContract
            {
                MarketCode = "088691",
                MarketName = "GOLD - COMMODITY EXCHANGE INC.",
                Category = CftcContractCategory.Metals,
            },
            new CftcContract
            {
                MarketCode = "084691",
                MarketName = "SILVER - COMMODITY EXCHANGE INC.",
                Category = CftcContractCategory.Metals,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var verify = Fixture.CreateDbContext();
        var results = await new CftcContractRepository(verify)
            .Search("front month gold")
            .AsNoTracking()
            .ToListAsync();

        results.Select(c => c.MarketCode).Should().Contain("088691");
    }

    // A family word is also the standard contract's alias, so the family has to win here or the
    // micro contract disappears from the search.
    [Theory]
    [InlineData("bitcoin", "133741", "133742")]
    [InlineData("BTC", "133741", "133742")]
    [InlineData("ethereum", "146021", "146022")]
    [InlineData("eth", "146021", "146022")]
    [InlineData("crypto", "133741", "133742", "146021", "146022")]
    [InlineData("micro bitcoin", "133742")]
    public async Task Search_CryptoWord_ReturnsStandardAndMicroContracts(
        string query,
        params string[] expectedCodes
    )
    {
        await SeedCryptoContracts();

        await using var verify = Fixture.CreateDbContext();
        var results = await new CftcContractRepository(verify)
            .Search(query)
            .AsNoTracking()
            .ToListAsync();

        results.Select(c => c.MarketCode).Should().BeEquivalentTo(expectedCodes);
    }

    [Theory]
    [InlineData("bitcoin", "133741")]
    [InlineData("micro bitcoin", "133742")]
    [InlineData("ethereum", "146021")]
    [InlineData("micro ether", "146022")]
    public async Task GetByMarketCode_CryptoWord_ResolvesOneContract(
        string marketCode,
        string expectedCode
    )
    {
        await SeedCryptoContracts();

        await using var verify = Fixture.CreateDbContext();
        var results = await new CftcContractRepository(verify)
            .GetByMarketCode(marketCode)
            .AsNoTracking()
            .ToListAsync();

        results.Should().ContainSingle().Which.MarketCode.Should().Be(expectedCode);
    }

    private async Task SeedCryptoContracts()
    {
        (string Code, string Name, CftcContractCategory Category)[] contracts =
        [
            ("133741", "Bitcoin (CME)", CftcContractCategory.Crypto),
            ("133742", "Micro Bitcoin (CME)", CftcContractCategory.Crypto),
            ("146021", "Ether Cash Settled (CME)", CftcContractCategory.Crypto),
            ("146022", "Micro Ether (CME)", CftcContractCategory.Crypto),
            ("088691", "Gold (COMEX)", CftcContractCategory.Metals),
        ];
        DbContext.AddRange(
            contracts.Select(c => new CftcContract
            {
                MarketCode = c.Code,
                MarketName = c.Name,
                Category = c.Category,
            })
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }
}
