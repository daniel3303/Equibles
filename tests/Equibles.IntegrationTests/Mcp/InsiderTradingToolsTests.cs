using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Mcp.Captures;
using Equibles.InsiderTrading.Mcp.Tools;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class InsiderTradingToolsTests : ParadeDbMcpTestBase
{
    public InsiderTradingToolsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private InsiderTradingTools Sut() => Sut(DbContext);

    private InsiderTradingTools Sut(
        EquiblesFinancialDbContext context,
        IDisplayNameSource displayNameSource = null
    ) =>
        new(
            new InsiderTransactionRepository(context),
            new InsiderOwnerRepository(context),
            new Form144FilingRepository(context),
            new EquityIssuerRepository(context),
            new StockSplitRepository(context),
            ErrorManager,
            NullLogger<InsiderTradingTools>(),
            displayNameSource: displayNameSource
        );

    // ── Helpers ────────────────────────────────────────────────────────

    private static EquityIssuer CreateStock(string ticker = "AAPL", string name = "Apple Inc.")
    {
        return Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            Cik: Random.Shared.NextInt64(1_000_000_000L, 9_999_999_999L).ToString()
        );
    }

    private static InsiderOwner CreateOwner(
        string cik = "0001234567",
        string name = "John Doe",
        string city = "New York",
        string state = "NY",
        bool isDirector = true,
        bool isOfficer = false,
        string officerTitle = null,
        bool isTenPercentOwner = false
    )
    {
        return new InsiderOwner
        {
            OwnerCik = cik,
            Name = name,
            City = city,
            StateOrCountry = state,
            IsDirector = isDirector,
            IsOfficer = isOfficer,
            OfficerTitle = officerTitle,
            IsTenPercentOwner = isTenPercentOwner,
        };
    }

    private static InsiderTransaction CreateTransaction(
        EquityIssuer stock,
        InsiderOwner owner,
        DateOnly? transactionDate = null,
        DateOnly? filingDate = null,
        TransactionCode code = TransactionCode.Purchase,
        long shares = 1000,
        decimal pricePerShare = 150.00m,
        AcquiredDisposed acquiredDisposed = AcquiredDisposed.Acquired,
        long sharesOwnedAfter = 5000,
        string securityTitle = "Common Stock",
        string accessionNumber = "0001234567-24-000001",
        InsiderSecurityKind securityKind = InsiderSecurityKind.NonDerivative
    )
    {
        return new InsiderTransaction
        {
            SecurityKind = securityKind,
            EquityIssuerId = stock.Id,
            InsiderOwnerId = owner.Id,
            InsiderOwner = owner,
            TransactionDate = transactionDate ?? new DateOnly(2024, 6, 14),
            FilingDate = filingDate ?? (transactionDate ?? new DateOnly(2024, 6, 14)).AddDays(1),
            TransactionCode = code,
            Shares = shares,
            PricePerShare = pricePerShare,
            AcquiredDisposed = acquiredDisposed,
            SharesOwnedAfter = sharesOwnedAfter,
            OwnershipNature = OwnershipNature.Direct,
            SecurityTitle = securityTitle,
            AccessionNumber = accessionNumber,
        };
    }

    private async Task SeedStock(EquityIssuer stock)
    {
        DbContext.Set<EquityIssuer>().Add(stock);
        await DbContext.SaveChangesAsync();
    }

    private async Task SeedOwner(InsiderOwner owner)
    {
        DbContext.Set<InsiderOwner>().Add(owner);
        await DbContext.SaveChangesAsync();
    }

    private async Task SeedTransaction(InsiderTransaction transaction)
    {
        DbContext.Set<InsiderTransaction>().Add(transaction);
        await DbContext.SaveChangesAsync();
    }

    // ══════════════════════════════════════════════════════════════════
    // GetInsiderTransactions
    // ══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task GetInsiderTransactions_DisplayNamesUseThePrintedPageAndKeepFiledSearch()
    {
        var stock = CreateStock("ACME", "ACME SYSTEMS INC");
        var newest = CreateOwner(cik: "1234567", name: "ARDEN, DR A");
        var older = CreateOwner(cik: "0001234568", name: "BLAKE, B");
        await SeedStock(stock);
        await SeedOwner(newest);
        await SeedOwner(older);
        await SeedTransaction(CreateTransaction(stock, newest, new DateOnly(2024, 6, 14)));
        await SeedTransaction(
            CreateTransaction(
                stock,
                older,
                new DateOnly(2024, 6, 13),
                accessionNumber: "0001234568-24-000001"
            )
        );
        var company = new DisplayNameRequest.Company(stock.Id, stock.Name);
        var owner = new DisplayNameRequest.InsiderOwner("0001234567", newest.Name);
        var source = Substitute.For<IDisplayNameSource>();
        source
            .Resolve(
                Arg.Any<IReadOnlyCollection<DisplayNameRequest>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new Dictionary<DisplayNameRequest, string>
                {
                    [company] = "Acme Systems",
                    [owner] = "Avery Arden",
                }
            );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(DbContext, source).GetInsiderTransactions("ACME", maxResults: 1);

        var capture = scope.Get<InsiderTransactionsCapture>();
        capture.CompanyName.Should().Be("Acme Systems");
        capture.FiledCompanyName.Should().Be(stock.Name);
        capture.Ticker.Should().Be("ACME");
        capture.Total.Should().Be(2);
        var row = capture.Rows.Should().ContainSingle().Which;
        row.Insider.Should().Be("Avery Arden");
        row.FiledInsiderName.Should().Be(newest.Name);
        result.Should().Contain("Acme Systems (ACME)").And.Contain("| Avery Arden |");
        await source
            .Received(1)
            .Resolve(
                Arg.Is<IReadOnlyCollection<DisplayNameRequest>>(items =>
                    items.Count == 2 && items.Contains(company) && items.Contains(owner)
                ),
                Arg.Any<CancellationToken>()
            );
        source.ReceivedCalls().Should().ContainSingle();

        var searched = await Sut(DbContext, source)
            .GetInsiderTransactions("ACME", insiderName: "ARDEN, DR");
        searched.Should().Contain("| Avery Arden |");
        var displaySearch = await Sut(DbContext, source)
            .GetInsiderTransactions("ACME", insiderName: "AVERY");
        displaySearch.Should().Contain("matching the given filters");
        var standalone = await Sut().GetInsiderTransactions("ACME", maxResults: 1);
        standalone.Should().Contain("ACME SYSTEMS INC (ACME)").And.Contain("| ARDEN, DR A |");
    }

    [Fact]
    public async Task GetInsiderTransactions_StockNotFound_ReturnsNotFoundMessage()
    {
        var result = await Sut().GetInsiderTransactions("ZZZZ");

        result.Should().Contain("Stock 'ZZZZ' not found.");
    }

    [Fact]
    public async Task GetInsiderTransactions_StockWithNoTransactions_ReturnsNoTransactionsMessage()
    {
        await SeedStock(CreateStock("AAPL", "Apple Inc."));

        var result = await Sut().GetInsiderTransactions("AAPL");

        result.Should().Contain("No insider transactions found for AAPL.");
    }

    [Fact]
    public async Task GetInsiderTransactions_StockWithTransactions_ReturnsFormattedTable()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        var owner = CreateOwner(
            name: "Tim Cook",
            isDirector: false,
            isOfficer: true,
            officerTitle: "CEO"
        );
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(
            CreateTransaction(
                stock,
                owner,
                transactionDate: new DateOnly(2024, 3, 15),
                code: TransactionCode.Sale,
                shares: 50000,
                pricePerShare: 175.50m,
                acquiredDisposed: AcquiredDisposed.Disposed,
                sharesOwnedAfter: 200000,
                accessionNumber: "0001-24-000001"
            )
        );

        var result = await Sut().GetInsiderTransactions("AAPL");

        result.Should().Contain("Apple Inc. (AAPL)");
        result.Should().Contain("Tim Cook");
        result.Should().Contain("CEO");
        result.Should().Contain("Sell");
        result.Should().Contain("2024-03-15");
        result.Should().Contain("50,000");
        result.Should().Contain("$175.50");
        result.Should().Contain("200,000");
    }

    [Fact]
    public async Task GetInsiderTransactions_MultipleTransactions_OrderedByDateDescending()
    {
        EquityIssuer stock = CreateStock("MSFT", "Microsoft Corp.");
        var owner = CreateOwner(cik: "0001111111", name: "Satya Nadella", isDirector: true);
        await SeedStock(stock);
        await SeedOwner(owner);

        DbContext
            .Set<InsiderTransaction>()
            .AddRange(
                CreateTransaction(
                    stock,
                    owner,
                    transactionDate: new DateOnly(2024, 1, 10),
                    accessionNumber: "0001-24-000001"
                ),
                CreateTransaction(
                    stock,
                    owner,
                    transactionDate: new DateOnly(2024, 6, 20),
                    accessionNumber: "0001-24-000002"
                ),
                CreateTransaction(
                    stock,
                    owner,
                    transactionDate: new DateOnly(2024, 3, 15),
                    accessionNumber: "0001-24-000003"
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetInsiderTransactions("MSFT");

        var dateNew = result.IndexOf("2024-06-20", StringComparison.Ordinal);
        var dateMid = result.IndexOf("2024-03-15", StringComparison.Ordinal);
        var dateOld = result.IndexOf("2024-01-10", StringComparison.Ordinal);

        dateNew.Should().BeLessThan(dateMid);
        dateMid.Should().BeLessThan(dateOld);
    }

    [Fact]
    public async Task GetInsiderTransactions_RepairedPriceOf28Decimals_StatesTheDaysTotal()
    {
        // A repaired price is a quotient stored at full precision: Postgres adds such products to
        // more digits than a .NET decimal holds.
        EquityIssuer stock = CreateStock("SUM", "Sum Corp.");
        var owner = CreateOwner();
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(
            CreateTransaction(
                stock,
                owner,
                shares: 3_000_000,
                pricePerShare: 10m / 3m,
                accessionNumber: "0001-24-000001"
            )
        );
        await SeedTransaction(
            CreateTransaction(
                stock,
                owner,
                shares: 1_000_000,
                pricePerShare: 6m,
                accessionNumber: "0001-24-000002"
            )
        );

        var result = await Sut().GetInsiderTransactions("SUM");

        result
            .Should()
            .Contain(
                "- 2024-06-14, John Doe, Buy, Common Stock: 2 prints, 4,000,000 shares, $16,000,000, average $4.00; 10b5-1 checked 0, not checked 0, not recorded 2"
            )
            .And.Contain("- John Doe, Buy: 2 prints, $16,000,000");
    }

    [Fact]
    public async Task GetInsiderTransactions_PriceCorrectedWhileItReads_TotalsAndRowsAgree()
    {
        EquityIssuer stock = CreateStock("FIX", "Fix Corp.");
        var owner = CreateOwner();
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(CreateTransaction(stock, owner, shares: 100, pricePerShare: 1_000m));
        var correction = new CorrectionAfterTheTotals(async () =>
        {
            await using var writer = Fixture.CreateDbContext();
            await writer
                .Set<InsiderTransaction>()
                .ExecuteUpdateAsync(set => set.SetProperty(t => t.PricePerShare, 10m));
        });
        await using var reading = Fixture.CreateDbContext(options =>
            options.AddInterceptors(correction)
        );

        var result = await Sut(reading).GetInsiderTransactions("FIX");

        correction.Ran.Should().BeTrue();
        result.Should().Contain("- John Doe, Buy: 1 print, $100,000");
        result.Should().Contain("| 100 | $1,000.00 | $100,000 |");
    }

    // Commits a write once the statement that sums the transactions has answered.
    private sealed class CorrectionAfterTheTotals(Func<Task> correct) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                !Ran
                && command.CommandText.Contains("InsiderTransaction", StringComparison.Ordinal)
                && command.CommandText.Contains("GROUP BY", StringComparison.Ordinal)
            )
            {
                Ran = true;
                await correct();
            }
            return result;
        }
    }

    [Fact]
    public async Task GetInsiderTransactions_InsiderNameFilter_NarrowsTheTotals()
    {
        EquityIssuer stock = CreateStock("NAR", "Narrow Corp.");
        var ann = CreateOwner("0001111101", "Ann Director");
        var bob = CreateOwner("0001111102", "Bob Officer");
        await SeedStock(stock);
        await SeedOwner(ann);
        await SeedOwner(bob);
        await SeedTransaction(
            CreateTransaction(stock, ann, shares: 100, accessionNumber: "0001-24-000001")
        );
        await SeedTransaction(
            CreateTransaction(stock, bob, shares: 200, accessionNumber: "0001-24-000002")
        );

        var result = await Sut().GetInsiderTransactions("NAR", insiderName: "ann");

        result.Should().Contain("- Ann Director, Buy: 1 print, $15,000");
        result.Should().NotContain("Bob Officer");
    }

    [Fact]
    public async Task GetInsiderTransactions_TiedDates_OrderByFilingIdentityAndKeepTheDayWhole()
    {
        EquityIssuer stock = CreateStock("TIE", "Tie Corp.");
        var alpha = CreateOwner("0001111101", "Alpha Insider");
        var bravo = CreateOwner("0001111102", "Bravo Insider");
        var charlie = CreateOwner("0001111103", "Charlie Insider");
        var delta = CreateOwner("0001111104", "Delta Insider");
        await SeedStock(stock);
        await SeedOwner(alpha);
        await SeedOwner(bravo);
        await SeedOwner(charlie);
        await SeedOwner(delta);

        var day = new DateOnly(2026, 4, 23);
        DbContext
            .Set<InsiderTransaction>()
            .AddRange(
                CreateTransaction(stock, delta, day, day, accessionNumber: "0001-26-000004"),
                CreateTransaction(stock, charlie, day, day, accessionNumber: "0001-26-000003"),
                CreateTransaction(stock, bravo, day, day, accessionNumber: "0001-26-000002"),
                CreateTransaction(stock, alpha, day, day, accessionNumber: "0001-26-000001")
            );
        await DbContext.SaveChangesAsync();

        // A page of two reaches past its edge to finish the day, in filing order; an offset inside
        // that day starts after it.
        var result = await Sut().GetInsiderTransactions("TIE", maxResults: 2);
        var inside = await Sut().GetInsiderTransactions("TIE", maxResults: 2, offset: 2);

        result.Should().Contain("Showing transactions 1-4 of 4");
        new[] { "Alpha Insider", "Bravo Insider", "Charlie Insider", "Delta Insider" }
            .Select(name => result.IndexOf(name, StringComparison.Ordinal))
            .Should()
            .BeInAscendingOrder()
            .And.NotContain(-1);
        inside
            .Should()
            .Contain(
                "_Rows 3-4 fall inside 2026-04-23, a trade day an earlier page shows whole; no later transactions match._"
            );
    }

    [Fact]
    public async Task GetInsiderTransactions_RespectsMaxResults()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        var owner = CreateOwner(name: "Insider A");
        await SeedStock(stock);
        await SeedOwner(owner);

        for (var i = 0; i < 5; i++)
        {
            DbContext
                .Set<InsiderTransaction>()
                .Add(
                    CreateTransaction(
                        stock,
                        owner,
                        transactionDate: new DateOnly(2024, 1 + i, 1),
                        accessionNumber: $"0001-24-{i:D6}"
                    )
                );
        }
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetInsiderTransactions("AAPL", maxResults: 3);

        result.Should().Contain("Showing transactions 1-3 of 5");
    }

    [Fact]
    public async Task GetInsiderTransactions_AcquiredTransaction_ShowsBuy()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        var owner = CreateOwner(name: "Buyer");
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(
            CreateTransaction(
                stock,
                owner,
                code: TransactionCode.Purchase,
                acquiredDisposed: AcquiredDisposed.Acquired
            )
        );

        var result = await Sut().GetInsiderTransactions("AAPL");

        result.Should().Contain("Buy");
    }

    [Fact]
    public async Task GetInsiderTransactions_AwardTransaction_ShowsAward()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        var owner = CreateOwner(name: "Awardee");
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(
            CreateTransaction(
                stock,
                owner,
                code: TransactionCode.Award,
                acquiredDisposed: AcquiredDisposed.Acquired
            )
        );

        var result = await Sut().GetInsiderTransactions("AAPL");

        result.Should().Contain("Award");
    }

    [Fact]
    public async Task GetInsiderTransactions_GiftTransaction_ShowsGift()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        var owner = CreateOwner(name: "Gifter");
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(
            CreateTransaction(
                stock,
                owner,
                code: TransactionCode.Gift,
                acquiredDisposed: AcquiredDisposed.Disposed
            )
        );

        var result = await Sut().GetInsiderTransactions("AAPL");

        result.Should().Contain("Gift");
    }

    [Fact]
    public async Task GetInsiderTransactions_ExerciseTransaction_ShowsExercise()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        var owner = CreateOwner(name: "Exerciser");
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(
            CreateTransaction(
                stock,
                owner,
                code: TransactionCode.Exercise,
                acquiredDisposed: AcquiredDisposed.Acquired
            )
        );

        var result = await Sut().GetInsiderTransactions("AAPL");

        result.Should().Contain("Exercise");
    }

    [Fact]
    public async Task GetInsiderTransactions_OwnerWithMultipleRoles_ShowsAllRoles()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        var owner = CreateOwner(
            name: "Multi Role",
            isDirector: true,
            isOfficer: true,
            officerTitle: "CFO",
            isTenPercentOwner: true
        );
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(CreateTransaction(stock, owner));

        var result = await Sut().GetInsiderTransactions("AAPL");

        result.Should().Contain("Director");
        result.Should().Contain("CFO");
        result.Should().Contain("10% Owner");
    }

    [Fact]
    public async Task GetInsiderTransactions_OwnerWithNoRoles_ShowsInsider()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        var owner = CreateOwner(
            name: "Plain Insider",
            isDirector: false,
            isOfficer: false,
            isTenPercentOwner: false
        );
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(CreateTransaction(stock, owner));

        var result = await Sut().GetInsiderTransactions("AAPL");

        result.Should().Contain("Insider");
    }

    [Fact]
    public async Task GetInsiderTransactions_ContainsTableHeader()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        var owner = CreateOwner(name: "Header Test");
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(CreateTransaction(stock, owner));

        var result = await Sut().GetInsiderTransactions("AAPL");

        result
            .Should()
            .Contain(
                "| Date | Filed | Insider | Role | Type | Shares | Price | Value | Owned After | Security | Ownership | Holding | 10b5-1 |"
            );
    }

    // ══════════════════════════════════════════════════════════════════
    [Fact]
    public async Task GetInsiderTransactions_OffsetPagesNewestFirst_AndRejectsPastEnd()
    {
        EquityIssuer stock = CreateStock();
        var owner = CreateOwner();
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(
            CreateTransaction(stock, owner, new DateOnly(2024, 1, 1), accessionNumber: "old")
        );
        await SeedTransaction(
            CreateTransaction(stock, owner, new DateOnly(2024, 2, 1), accessionNumber: "middle")
        );
        await SeedTransaction(
            CreateTransaction(stock, owner, new DateOnly(2024, 3, 1), accessionNumber: "new")
        );

        var page = await Sut().GetInsiderTransactions("AAPL", maxResults: 1, offset: 1);
        var pastEnd = await Sut().GetInsiderTransactions("AAPL", offset: 3);

        page.Should()
            .Contain("2024-02-01")
            .And.NotContain("2024-03-01")
            .And.NotContain("2024-01-01");
        page.Should().Contain("Showing results 2-2 of 3");
        pastEnd.Should().Contain("No results at offset 3 - only 3 insider transactions match");
    }

    [Fact]
    public async Task GetInsiderTransactions_InvertedDateRange_ReturnsExplicitError()
    {
        EquityIssuer stock = CreateStock();
        await SeedStock(stock);

        var result = await Sut()
            .GetInsiderTransactions("AAPL", fromDate: "2024-12-31", toDate: "2024-01-01");

        result.Should().Be("fromDate must be on or before toDate.");
    }

    // GetInsiderOwnership
    // ══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task GetInsiderOwnership_StockNotFound_ReturnsNotFoundMessage()
    {
        var result = await Sut().GetInsiderOwnership("ZZZZ");

        result.Should().Contain("Stock 'ZZZZ' not found.");
    }

    [Fact]
    public async Task GetInsiderOwnership_ReturnsOwnershipSummary()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        var owner = CreateOwner(
            name: "Tim Cook",
            isDirector: false,
            isOfficer: true,
            officerTitle: "CEO"
        );
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(CreateTransaction(stock, owner, accessionNumber: "0001-24-000001"));

        var result = await Sut().GetInsiderOwnership("AAPL");

        result.Should().Contain("Insider ownership summary for Apple Inc. (AAPL):");
        result.Should().Contain("Tim Cook");
        result.Should().Contain("CEO");
    }

    [Fact]
    public async Task GetInsiderOwnership_NoData_ReturnsNoDataMessage()
    {
        await SeedStock(CreateStock("AAPL", "Apple Inc."));

        var result = await Sut().GetInsiderOwnership("AAPL");

        result.Should().Contain("No insider ownership data found for AAPL.");
    }

    // ══════════════════════════════════════════════════════════════════
    // SearchInsiders
    // ══════════════════════════════════════════════════════════════════
    //
    // The repository uses EF.Functions.ILike — pre-Postgres, the InMemory provider
    // threw on ILike and the tests asserted on the catch-block error message.
    // Real Postgres handles ILike natively, so we now assert on the real match.

    [Fact]
    public async Task SearchInsiders_MatchesByPartialName_ReturnsResults()
    {
        DbContext
            .Set<InsiderOwner>()
            .AddRange(
                CreateOwner(cik: "0000111", name: "Warren Buffett"),
                CreateOwner(cik: "0000222", name: "Charlie Munger"),
                CreateOwner(cik: "0000333", name: "Bill Gates")
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchInsiders("buffett");

        result.Should().Contain("Warren Buffett");
        result.Should().NotContain("Charlie Munger");
        result.Should().NotContain("Bill Gates");
    }

    [Fact]
    public async Task SearchInsiders_IsCaseInsensitive()
    {
        DbContext.Set<InsiderOwner>().Add(CreateOwner(name: "Warren Buffett"));
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchInsiders("WARREN");

        result.Should().Contain("Warren Buffett");
    }

    [Fact]
    public async Task SearchInsiders_NoMatches_ReturnsNotFoundMessage()
    {
        DbContext.Set<InsiderOwner>().Add(CreateOwner(name: "Warren Buffett"));
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchInsiders("Nonexistent");

        result.Should().Contain("No match for 'Nonexistent' in the tracked SEC insider set");
    }

    [Fact]
    public async Task SearchInsiders_OfficerWithoutTitle_FallsBackToOfficerLabel()
    {
        // SEC Form 4 filings sometimes mark IsOfficer=true but leave the
        // OfficerTitle blank (the filer omitted the title text). GetRole's
        // `OfficerTitle ?? "Officer"` fallback ensures the rendered output
        // still shows a meaningful role label. A regression that drops the
        // fallback would render "| name | cik |  | location |" — a hole
        // where the role belongs, surfacing as missing role badges in the
        // MCP tool's response. Pin the fallback so it can't silently
        // disappear.
        DbContext
            .Set<InsiderOwner>()
            .Add(
                CreateOwner(
                    name: "Anonymous Officer",
                    isDirector: false,
                    isOfficer: true,
                    officerTitle: null
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchInsiders("Anonymous");

        result.Should().Contain("Anonymous Officer");
        result.Should().Contain("Officer");
    }

    [Fact]
    public async Task GetInsiderTransactions_InsiderNameFilter_LimitsToMatchingInsiders()
    {
        // The insiderName filter is the pivot SearchInsiders points at: it matches the
        // SEC-filed name with the same case-insensitive token-AND contract (ILike, so
        // Postgres-only). Rows by other insiders must not leak through.
        EquityIssuer stock = CreateStock("NVDA", "NVIDIA Corp");
        var huang = CreateOwner(cik: "0000111001", name: "HUANG JEN HSUN");
        var kress = CreateOwner(cik: "0000111002", name: "Kress Colette");
        await SeedStock(stock);
        await SeedOwner(huang);
        await SeedOwner(kress);
        await SeedTransaction(CreateTransaction(stock, huang, accessionNumber: "0001-24-110001"));
        await SeedTransaction(CreateTransaction(stock, kress, accessionNumber: "0001-24-110002"));

        var result = await Sut().GetInsiderTransactions("NVDA", insiderName: "huang");

        result.Should().Contain("HUANG JEN HSUN");
        result.Should().NotContain("Kress Colette");
    }

    [Fact]
    public async Task GetInsiderTransactions_InsiderNameFilter_NoMatch_SaysFiltersMatchedNothing()
    {
        // A filtered empty result must not read like "this stock has no insider data".
        EquityIssuer stock = CreateStock("NVDA", "NVIDIA Corp");
        var owner = CreateOwner(cik: "0000111003", name: "Kress Colette");
        await SeedStock(stock);
        await SeedOwner(owner);
        await SeedTransaction(CreateTransaction(stock, owner, accessionNumber: "0001-24-110003"));

        var result = await Sut().GetInsiderTransactions("NVDA", insiderName: "Nonexistent");

        result
            .Should()
            .Contain("No insider transactions found for NVDA matching the given filters.");
    }

    [Fact]
    public async Task SearchInsiders_NoRoleFlags_ShowsInsiderFallback()
    {
        // Some SEC filings create an InsiderOwner with all role flags false and
        // no officer title (e.g., a reporting person whose role wasn't classified).
        // The role column must still show a label — "Insider" — not an empty cell.
        DbContext
            .Set<InsiderOwner>()
            .Add(
                CreateOwner(
                    name: "Unclassified Person",
                    isDirector: false,
                    isOfficer: false,
                    officerTitle: null,
                    isTenPercentOwner: false
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchInsiders("Unclassified");

        result.Should().Contain("Unclassified Person");
        result.Should().Contain("Insider");
    }

    [Fact]
    public async Task SearchInsiders_ShowsCompanyOfMostRecentFiling()
    {
        // The company column is the disambiguator for common surnames and carries the
        // ticker the sibling (ticker-keyed) tools need. It comes from the owner's most
        // recent transaction issuer.
        EquityIssuer older = CreateStock("INTC", "Intel Corp");
        EquityIssuer newer = CreateStock("NVDA", "NVIDIA Corp");
        var owner = CreateOwner(cik: "0000222001", name: "HUANG JEN HSUN");
        await SeedStock(older);
        await SeedStock(newer);
        await SeedOwner(owner);
        await SeedTransaction(
            CreateTransaction(
                older,
                owner,
                transactionDate: new DateOnly(2020, 1, 10),
                accessionNumber: "0001-24-220001"
            )
        );
        await SeedTransaction(
            CreateTransaction(
                newer,
                owner,
                transactionDate: new DateOnly(2024, 6, 20),
                accessionNumber: "0001-24-220002"
            )
        );

        var result = await Sut().SearchInsiders("Huang");

        result.Should().Contain("| Name | CIK | Role | Company (latest filing) | Location |");
        result.Should().Contain("NVIDIA Corp (NVDA)");
        result.Should().NotContain("Intel Corp (INTC)");
    }

    [Fact]
    public async Task SearchInsiders_OwnerWithoutTransactions_ShowsDashForCompany()
    {
        await SeedOwner(CreateOwner(cik: "0000222002", name: "Dormant Person"));

        var result = await Sut().SearchInsiders("Dormant");

        result.Should().Contain("Dormant Person");
        result.Should().Contain("| - |");
    }

    [Fact]
    public async Task SearchInsiders_OrdersByMostRecentFilingActivity()
    {
        // Without an ORDER BY, Postgres returns an arbitrary subset/order for common
        // surnames. The contract is: most recently active filers first, never-filed
        // owners last (the DESC NULLS FIRST trap), name as tie-breaker.
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        var stale = CreateOwner(cik: "0000333001", name: "Smith Stale");
        var active = CreateOwner(cik: "0000333002", name: "Smith Active");
        var neverFiled = CreateOwner(cik: "0000333003", name: "Smith Neverfiled");
        await SeedStock(stock);
        await SeedOwner(stale);
        await SeedOwner(active);
        await SeedOwner(neverFiled);
        await SeedTransaction(
            CreateTransaction(
                stock,
                stale,
                transactionDate: new DateOnly(2020, 1, 10),
                accessionNumber: "0001-24-330001"
            )
        );
        await SeedTransaction(
            CreateTransaction(
                stock,
                active,
                transactionDate: new DateOnly(2024, 6, 20),
                accessionNumber: "0001-24-330002"
            )
        );

        var result = await Sut().SearchInsiders("Smith");

        var activeAt = result.IndexOf("Smith Active", StringComparison.Ordinal);
        var staleAt = result.IndexOf("Smith Stale", StringComparison.Ordinal);
        var neverAt = result.IndexOf("Smith Neverfiled", StringComparison.Ordinal);
        activeAt.Should().BePositive();
        activeAt.Should().BeLessThan(staleAt);
        staleAt.Should().BeLessThan(neverAt);
    }

    [Fact]
    public async Task SearchInsiders_Truncated_AppendsTruncationNote()
    {
        DbContext
            .Set<InsiderOwner>()
            .AddRange(
                CreateOwner(cik: "0000444001", name: "Trunc One"),
                CreateOwner(cik: "0000444002", name: "Trunc Two"),
                CreateOwner(cik: "0000444003", name: "Trunc Three")
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchInsiders("Trunc", maxResults: 2);

        result
            .Should()
            .Contain(
                "Showing results 1-2 of 3 - raise maxResults (max 500) or pass offset=2 to continue."
            );
    }

    [Fact]
    public async Task SearchInsiders_OffsetPaging_TiedNamesSplitCleanlyAcrossPages()
    {
        // Four owners tied on the name sort key so only the CIK tiebreak orders them —
        // exactly where a partial order would repeat or skip rows between offset pages.
        var ciks = new[] { "0000555001", "0000555002", "0000555003", "0000555004" };
        var insertionOrder = new[] { ciks[3], ciks[1], ciks[0], ciks[2] };
        DbContext
            .Set<InsiderOwner>()
            .AddRange(insertionOrder.Select(cik => CreateOwner(cik: cik, name: "Paged Insider")));
        await DbContext.SaveChangesAsync();

        var page1 = await Sut().SearchInsiders("Paged", maxResults: 2);
        var page2 = await Sut().SearchInsiders("Paged", maxResults: 2, offset: 2);

        var onPage1 = ciks.Where(c => page1.Contains(c)).ToList();
        var onPage2 = ciks.Where(c => page2.Contains(c)).ToList();
        onPage1.Should().Equal(ciks[0], ciks[1]);
        onPage2.Should().Equal(ciks[2], ciks[3]);
        page1
            .IndexOf(ciks[0], StringComparison.Ordinal)
            .Should()
            .BeLessThan(page1.IndexOf(ciks[1], StringComparison.Ordinal));
        page2
            .IndexOf(ciks[2], StringComparison.Ordinal)
            .Should()
            .BeLessThan(page2.IndexOf(ciks[3], StringComparison.Ordinal));
        page2.Should().Contain("Showing results 3-4 of 4 (the last page).");
    }

    [Fact]
    public async Task OrderDiscoveryMatches_NullCikTie_EndsWithOwnerId()
    {
        var first = CreateOwner(cik: null, name: "Null CIK Insider");
        first.Id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var second = CreateOwner(cik: null, name: "Null CIK Insider");
        second.Id = Guid.Parse("00000000-0000-0000-0000-000000000002");
        DbContext.Set<InsiderOwner>().AddRange(second, first);
        await DbContext.SaveChangesAsync();

        var orderedIds = await DbContext
            .Set<InsiderOwner>()
            .Where(o => o.Name == "Null CIK Insider")
            .OrderDiscoveryMatches()
            .Select(o => o.Id)
            .ToListAsync();

        orderedIds.Should().Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task SearchInsiders_PublicNameAlias_ResolvesFiledLegalName()
    {
        await SeedOwner(CreateOwner(cik: "0001197649", name: "HUANG JEN HSUN"));

        var result = await Sut().SearchInsiders("Jensen Huang");

        result.Should().Contain("HUANG JEN HSUN");
        result.Should().Contain("0001197649");
    }
}
