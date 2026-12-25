using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class SharesOutstandingProviderPostClosingTests : ParadeDbMcpTestBase
{
    private static readonly DateOnly Today = new(2026, 12, 18);

    private readonly FinancialConcept _coverCount = new()
    {
        Taxonomy = FactTaxonomy.Dei,
        Tag = "EntityCommonStockSharesOutstanding",
    };

    public SharesOutstandingProviderPostClosingTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task GetCurrentSharesEvidence_CorroboratedPostClosing13DA_SupersedesOlderCoverAndSplitAdjustsOnce()
    {
        var stock = SeedIssuer();
        SeedCoverFact(stock, 2_347_568, new DateOnly(2026, 10, 29), new DateOnly(2026, 11, 2));
        // Pre-closing 1-for-25 reverse split (already reflected in 10-Q and post-closing 13D/A).
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = stock.Id,
                PriceSeriesTicker = "AOMC",
                EffectiveDate = new DateOnly(2026, 10, 29),
                Numerator = 1,
                Denominator = 25,
            }
        );
        Seed8K(
            stock,
            "0001193125-26-493784",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "1.01,2.01,3.02,5.03"
        );
        Seed13DG(
            "0000902664-26-004833",
            "798528",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338,
            "Common Stock, par value $0.0001 per share"
        );
        await DbContext.SaveChangesAsync();

        var evidence = await BuildSut().GetCurrentSharesEvidence(stock);

        evidence.Should().NotBeNull();
        evidence.Shares.Should().Be(32_162_338);
        evidence.AsOf.Should().Be(new DateOnly(2026, 12, 9));
        evidence.Source.Should().Be(SharesOutstandingSourceKind.PostClosingBeneficialOwnership);
        evidence.SupersededPeriodicShares.Should().Be(2_347_568);

        // A subsequent 2-for-1 forward split AFTER 2026-12-09 adjusts 32,162,338 exactly once.
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = stock.Id,
                PriceSeriesTicker = "AOMC",
                EffectiveDate = new DateOnly(2026, 12, 15),
                Numerator = 2,
                Denominator = 1,
            }
        );
        await DbContext.SaveChangesAsync();

        var afterSplit = await BuildSut().GetCurrentSharesEvidence(stock);
        afterSplit.Shares.Should().Be(64_324_676);
        afterSplit.SupersededPeriodicShares.Should().Be(4_695_136);
    }

    [Fact]
    public async Task GetCurrentSharesEvidence_NewerPeriodicCover_SupersedesPostClosing13DA()
    {
        var stock = SeedIssuer();
        SeedCoverFact(stock, 2_347_568, new DateOnly(2026, 10, 29), new DateOnly(2026, 11, 2));
        Seed8K(
            stock,
            "0001193125-26-493784",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01,3.02"
        );
        Seed13DG(
            "0000902664-26-004833",
            "798528",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );
        SeedCoverFact(
            stock,
            32_500_000,
            new DateOnly(2026, 12, 14),
            new DateOnly(2026, 12, 16),
            DocumentType.TenK,
            "0001193125-26-500001"
        );
        await DbContext.SaveChangesAsync();

        var evidence = await BuildSut().GetCurrentSharesEvidence(stock);

        evidence.Shares.Should().Be(32_500_000);
        evidence.Source.Should().Be(SharesOutstandingSourceKind.PeriodicCover);
    }

    // The cover page repeats the issued shares, and the holder's filing quotes the same number.
    [Fact]
    public async Task GetCurrentSharesEvidence_PeriodicCountIsCorrected_KeepsItAgainst13DA()
    {
        var stock = SeedIssuer();
        foreach (
            var (sheet, filed, accession) in new[]
            {
                (new DateOnly(2026, 6, 30), new DateOnly(2026, 8, 3), "0001193125-26-300001"),
                (new DateOnly(2026, 9, 30), new DateOnly(2026, 11, 2), "0001193125-26-400001"),
            }
        )
        {
            SeedCoverFact(stock, 100_000_000, filed.AddDays(-4), filed, accession: accession);
            SeedSheetFact(stock, "CommonStockSharesIssued", 100_000_000, sheet, filed, accession);
            SeedSheetFact(stock, "TreasuryStockCommonShares", 20_000_000, sheet, filed, accession);
            SeedSheetFact(
                stock,
                "WeightedAverageNumberOfSharesOutstandingBasic",
                80_000_000,
                sheet,
                filed,
                accession,
                days: 91
            );
        }
        Seed8K(
            stock,
            "0001193125-26-493784",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01,3.02"
        );
        Seed13DG(
            "0000902664-26-004833",
            "798528",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            100_000_000
        );
        await DbContext.SaveChangesAsync();

        var evidence = await BuildSut().GetCurrentSharesEvidence(stock);

        evidence.Shares.Should().Be(80_000_000);
        evidence.Source.Should().Be(SharesOutstandingSourceKind.PeriodicCover);
        evidence.Correction.Reason.Should().Be(ShareCountCorrectionReason.OwnShares);
    }

    [Fact]
    public async Task GetCurrentSharesEvidence_WithoutCorroboratingClosing8K_Rejects13DA()
    {
        var stock = SeedIssuer();
        SeedCoverFact(stock, 2_347_568, new DateOnly(2026, 10, 29), new DateOnly(2026, 11, 2));
        // Only an earnings/Reg-FD 8-K (no closing item 2.01 / 3.02 / 5.01).
        Seed8K(
            stock,
            "0001193125-26-493784",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.02,7.01,8.01"
        );
        Seed13DG(
            "0000902664-26-004833",
            "798528",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );
        await DbContext.SaveChangesAsync();

        var evidence = await BuildSut().GetCurrentSharesEvidence(stock);

        evidence.Shares.Should().Be(2_347_568);
        evidence.Source.Should().Be(SharesOutstandingSourceKind.PeriodicCover);
    }

    [Fact]
    public async Task GetCurrentSharesEvidence_ConflictingPostClosing13DGCounts_RejectsAndKeepsCover()
    {
        var stock = SeedIssuer();
        SeedCoverFact(stock, 2_347_568, new DateOnly(2026, 10, 29), new DateOnly(2026, 11, 2));
        Seed8K(
            stock,
            "0001193125-26-493784",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        Seed13DG(
            "0000902664-26-004833",
            "798528",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );
        Seed13DG(
            "0000902664-26-004999",
            "798528",
            new DateOnly(2026, 12, 12),
            new DateOnly(2026, 12, 9),
            28_000_000
        );
        await DbContext.SaveChangesAsync();

        var evidence = await BuildSut().GetCurrentSharesEvidence(stock);

        evidence.Shares.Should().Be(2_347_568);
        evidence.Source.Should().Be(SharesOutstandingSourceKind.PeriodicCover);
    }

    [Fact]
    public async Task GetCurrentSharesEvidence_ForeignPrivateIssuerOrAdrOrMultiClass_Rejects13DA()
    {
        // FPI (20-F cover).
        var fpi = SeedIssuer(cik: "1000001", ticker: "FPI");
        SeedCoverFact(
            fpi,
            2_347_568,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            DocumentType.TwentyF,
            "0001000001-26-000001"
        );
        Seed8K(
            fpi,
            "0001000001-26-000002",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        Seed13DG(
            "0001000001-26-000003",
            "1000001",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );

        // ADR presentation.
        var adr = SeedIssuer(cik: "1000002", ticker: "ADRX");
        adr.Presentation.Listing.Security.RegistrationTitle =
            "American Depositary Shares, each representing 10 Ordinary Shares";
        SeedCoverFact(
            adr,
            2_347_568,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            DocumentType.TenQ,
            "0001000002-26-000001"
        );
        Seed8K(
            adr,
            "0001000002-26-000002",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        Seed13DG(
            "0001000002-26-000003",
            "1000002",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );

        // Multi-class (per-class cover facts).
        var multi = SeedIssuer(cik: "1000003", ticker: "MULT");
        var classAKey = Equibles.TestSupport.FinancialDimensionSeed.Key(
            DbContext,
            ("us-gaap:StatementClassOfStockAxis", "us-gaap:CommonClassAMember")
        );
        var classBKey = Equibles.TestSupport.FinancialDimensionSeed.Key(
            DbContext,
            ("us-gaap:StatementClassOfStockAxis", "us-gaap:CommonClassBMember")
        );
        DbContext.AddRange(
            new FinancialFact
            {
                EquityIssuerId = multi.Id,
                FinancialConceptId = _coverCount.Id,
                Unit = "shares",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = new DateOnly(2026, 10, 29),
                PeriodEnd = new DateOnly(2026, 10, 29),
                Value = 1_500_000,
                Form = DocumentType.TenQ,
                FiledDate = new DateOnly(2026, 11, 2),
                AccessionNumber = "0001000003-26-000001",
                DimensionsKey = classAKey,
            },
            new FinancialFact
            {
                EquityIssuerId = multi.Id,
                FinancialConceptId = _coverCount.Id,
                Unit = "shares",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = new DateOnly(2026, 10, 29),
                PeriodEnd = new DateOnly(2026, 10, 29),
                Value = 847_568,
                Form = DocumentType.TenQ,
                FiledDate = new DateOnly(2026, 11, 2),
                AccessionNumber = "0001000003-26-000001",
                DimensionsKey = classBKey,
            }
        );
        Seed8K(
            multi,
            "0001000003-26-000002",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        Seed13DG(
            "0001000003-26-000003",
            "1000003",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );

        await DbContext.SaveChangesAsync();

        var sut = BuildSut();
        (await sut.GetCurrentSharesEvidence(fpi)).Shares.Should().Be(2_347_568);
        (await sut.GetCurrentSharesEvidence(adr)).Shares.Should().Be(2_347_568);
        (await sut.GetCurrentSharesEvidence(multi)).Shares.Should().Be(2_347_568);
    }

    [Fact]
    public async Task ReadOwnershipInputsVersion_ChangesWhenPostClosing13DALands()
    {
        var stock = SeedIssuer();
        SeedCoverFact(stock, 2_347_568, new DateOnly(2026, 10, 29), new DateOnly(2026, 11, 2));
        Seed8K(
            stock,
            "0001193125-26-493784",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        await DbContext.SaveChangesAsync();

        var before = await BuildSut().ReadOwnershipInputsVersion(stock, CancellationToken.None);

        Seed13DG(
            "0000902664-26-004833",
            "798528",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );
        await DbContext.SaveChangesAsync();

        var after = await BuildSut().ReadOwnershipInputsVersion(stock, CancellationToken.None);
        after.Should().NotBe(before);
    }

    [Fact]
    public async Task GetCurrentSharesEvidence_PreEventCountOrFutureDates_AreRejected()
    {
        // Pre-event 13D/A count dated 2026-12-08 before closing 8-K event date 2026-12-09.
        var preEvent = SeedIssuer(cik: "2000001", ticker: "PREV");
        SeedCoverFact(
            preEvent,
            2_347_568,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            accession: "0002000001-26-000001"
        );
        Seed8K(
            preEvent,
            "0002000001-26-000002",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        Seed13DG(
            "0002000001-26-000003",
            "2000001",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 8),
            32_162_338
        );

        // Future 13D/A count (dated after Today = 2026-12-18).
        var futureCount = SeedIssuer(cik: "2000002", ticker: "FUTR");
        SeedCoverFact(
            futureCount,
            2_347_568,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            accession: "0002000002-26-000001"
        );
        Seed8K(
            futureCount,
            "0002000002-26-000002",
            new DateOnly(2026, 12, 18),
            new DateOnly(2026, 12, 18),
            "2.01"
        );
        Seed13DG(
            "0002000002-26-000003",
            "2000002",
            new DateOnly(2026, 12, 20),
            new DateOnly(2026, 12, 19),
            32_162_338
        );

        // Future closing 8-K event date (after Today).
        var futureClosing = SeedIssuer(cik: "2000003", ticker: "FCLZ");
        SeedCoverFact(
            futureClosing,
            2_347_568,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            accession: "0002000003-26-000001"
        );
        Seed8K(
            futureClosing,
            "0002000003-26-000002",
            new DateOnly(2026, 12, 20),
            new DateOnly(2026, 12, 19),
            "2.01"
        );
        Seed13DG(
            "0002000003-26-000003",
            "2000003",
            new DateOnly(2026, 12, 18),
            new DateOnly(2026, 12, 18),
            32_162_338
        );

        await DbContext.SaveChangesAsync();

        var sut = BuildSut();
        (await sut.GetCurrentSharesEvidence(preEvent))
            .Source.Should()
            .Be(SharesOutstandingSourceKind.PeriodicCover);
        (await sut.GetCurrentSharesEvidence(futureCount))
            .Source.Should()
            .Be(SharesOutstandingSourceKind.PeriodicCover);
        (await sut.GetCurrentSharesEvidence(futureClosing))
            .Source.Should()
            .Be(SharesOutstandingSourceKind.PeriodicCover);
    }

    [Theory]
    [InlineData(EquitySecurityKind.OrdinaryShare, "999999101")]
    [InlineData(EquitySecurityKind.TrustUnit, "028710101")]
    [InlineData(EquitySecurityKind.Other, "028710101")]
    public async Task GetCurrentSharesEvidence_IncompatiblePresentation_KeepsPeriodicCount(
        EquitySecurityKind kind,
        string cusip
    )
    {
        var stock = SeedIssuer(cik: "2000004", ticker: "CSIP", cusip: cusip);
        stock.Presentation.Listing.Security.SecurityType = kind;
        SeedCoverFact(
            stock,
            2_347_568,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            accession: "0002000004-26-000001"
        );
        Seed8K(
            stock,
            "0002000004-26-000002",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        Seed13DG(
            "0002000004-26-000003",
            "2000004",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338,
            cusip: "028710101"
        );
        await DbContext.SaveChangesAsync();

        var evidence = await BuildSut().GetCurrentSharesEvidence(stock);

        evidence.Shares.Should().Be(2_347_568);
        evidence.Source.Should().Be(SharesOutstandingSourceKind.PeriodicCover);
    }

    [Fact]
    public async Task GetCurrentSharesEvidence_CallerPassesUnloadedNavigationGraph_QueriesAuthoritativeAdrAndMultiClass()
    {
        // ADR presentation in DB, but caller passes a lightweight EquityIssuer shell with unloaded navigations.
        var adr = SeedIssuer(cik: "2000005", ticker: "UADR");
        adr.Presentation.Listing.Security.RegistrationTitle =
            "American Depositary Shares, each representing 10 Ordinary Shares";
        SeedCoverFact(
            adr,
            2_347_568,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            accession: "0002000005-26-000001"
        );
        Seed8K(
            adr,
            "0002000005-26-000002",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        Seed13DG(
            "0002000005-26-000003",
            "2000005",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );

        // Two active common securities in DB, but caller passes an unloaded EquityIssuer shell.
        var multiSec = SeedIssuer(cik: "2000006", ticker: "UMUL");
        var secondClass = new EquitySecurity
        {
            EquityIssuerId = multiSec.Id,
            SecurityType = EquitySecurityKind.OrdinaryShare,
            RegistrationType = ListedSecurityType.CommonShares,
            Listings =
            [
                new EquityListing
                {
                    Ticker = "UMULB",
                    MarketCountryCode = "US",
                    Active = true,
                },
            ],
        };
        multiSec.Securities.Add(secondClass);
        SeedCoverFact(
            multiSec,
            2_347_568,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            accession: "0002000006-26-000001"
        );
        Seed8K(
            multiSec,
            "0002000006-26-000002",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        Seed13DG(
            "0002000006-26-000003",
            "2000006",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );
        await DbContext.SaveChangesAsync();

        var adrShell = new EquityIssuer { Id = adr.Id, Cik = adr.Cik };
        var multiShell = new EquityIssuer { Id = multiSec.Id, Cik = multiSec.Cik };

        var sut = BuildSut();
        (await sut.GetCurrentSharesEvidence(adrShell))
            .Source.Should()
            .Be(SharesOutstandingSourceKind.PeriodicCover);
        (await sut.GetCurrentSharesEvidence(multiShell))
            .Source.Should()
            .Be(SharesOutstandingSourceKind.PeriodicCover);
    }

    // A class that left its US exchange is still quoted in Frankfurt by a line the company never requested. Only a requested
    // line there keeps it a second listed class, whose count the filing may state.
    [Theory]
    [InlineData(true, 32_162_338)]
    [InlineData(false, 2_347_568)]
    public async Task GetCurrentSharesEvidence_OtherClassLeftWithASecondLine_IsNoListedClass(
        bool secondLine,
        long shares
    )
    {
        var stock = SeedIssuer(cik: "2000008", ticker: "TWOC", cusip: "028710101");
        stock.Securities.Add(
            new EquitySecurity
            {
                EquityIssuerId = stock.Id,
                SecurityType = EquitySecurityKind.OrdinaryShare,
                RegistrationType = ListedSecurityType.CommonShares,
                Isin = "US0287102001",
                Listings =
                [
                    new EquityListing
                    {
                        Ticker = "TWOCB",
                        MarketCountryCode = "US",
                        Active = false,
                    },
                    new EquityListing
                    {
                        Ticker = "TWC",
                        MarketCountryCode = "DE",
                        MarketIdentifierCode = "XETR",
                        Active = true,
                        IsSecondLine = secondLine,
                        SecondLineIsin = secondLine ? "US0287102001" : null,
                    },
                ],
            }
        );
        SeedCoverFact(
            stock,
            2_347_568,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            accession: "0002000008-26-000001"
        );
        Seed8K(
            stock,
            "0002000008-26-000002",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        Seed13DG(
            "0002000008-26-000003",
            "2000008",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );
        await DbContext.SaveChangesAsync();

        (await BuildSut().GetCurrentSharesEvidence(stock)).Shares.Should().Be(shares);
    }

    [Fact]
    public async Task GetCurrentSharesEvidence_After400DaysWithoutNewerPeriodicCover_DoesNotRevertToOlderPeriodicCount()
    {
        var stock = SeedIssuer(cik: "2000007", ticker: "OLDP");
        SeedCoverFact(
            stock,
            2_347_568,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            accession: "0002000007-26-000001"
        );
        Seed8K(
            stock,
            "0002000007-26-000002",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        Seed13DG(
            "0002000007-26-000003",
            "2000007",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );
        await DbContext.SaveChangesAsync();

        var farFutureToday = new DateOnly(2028, 6, 1);
        var sut = BuildSut(farFutureToday);
        var evidence = await sut.GetCurrentSharesEvidence(stock);

        evidence.Shares.Should().Be(32_162_338);
        evidence.Source.Should().Be(SharesOutstandingSourceKind.PostClosingBeneficialOwnership);
    }

    [Fact]
    public async Task GetCurrentSharesEvidence_IncompleteShareStatements_KeepPeriodicCount()
    {
        var stock = SeedIssuer();
        var closed = Today.AddDays(-9);
        var filed = Today.AddDays(-7);
        SeedCoverFact(stock, 2_347_568, closed.AddDays(-40), closed.AddDays(-37));
        Seed8K(stock, "0001193125-26-493784", filed, closed, "2.01");
        Seed13DG("0000902664-26-004833", stock.Cik, filed, closed, null);
        Seed13DG("0000902664-26-004834", stock.Cik, filed, null, 32_162_338);
        await DbContext.SaveChangesAsync();

        var provider = BuildSut();
        var evidence = await provider.GetCurrentSharesEvidence(stock);
        evidence.Source.Should().Be(SharesOutstandingSourceKind.PeriodicCover);
        evidence.Shares.Should().Be(2_347_568);
        (await provider.GetPostClosingShareCounts([stock.Id])).Should().BeEmpty();
    }

    [Fact]
    public async Task GetPostClosingShareCounts_BatchPrefiltersAndResolvesOnlyCandidateIssuers()
    {
        var postClosingIssuer = SeedIssuer(cik: "798528", ticker: "AOMC");
        SeedCoverFact(
            postClosingIssuer,
            2_347_568,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            accession: "0000798528-26-000001"
        );
        Seed8K(
            postClosingIssuer,
            "0000798528-26-000002",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01"
        );
        Seed13DG(
            "0000798528-26-000003",
            "798528",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            32_162_338
        );

        var ordinaryIssuer = SeedIssuer(cik: "2000008", ticker: "ORDR");
        SeedCoverFact(
            ordinaryIssuer,
            10_000_000,
            new DateOnly(2026, 10, 29),
            new DateOnly(2026, 11, 2),
            accession: "0002000008-26-000001"
        );
        await DbContext.SaveChangesAsync();

        var results = await BuildSut()
            .GetPostClosingShareCounts([postClosingIssuer.Id, ordinaryIssuer.Id]);

        results.Should().ContainKey(postClosingIssuer.Id);
        results[postClosingIssuer.Id].Shares.Should().Be(32_162_338);
        results.Should().NotContainKey(ordinaryIssuer.Id);
    }

    [Theory]
    // The provider answers from a count-bearing filing: an eligible title on a sibling adds nothing.
    [InlineData(true)]
    // The issuer has only untitled filings: their new titles make no filing eligible.
    [InlineData(false)]
    public async Task ClassTitleReplay_NewTitles_ChangeNoAnswerAndNoInputsVersion(
        bool hasCountBearingFiling
    )
    {
        const string untitled = "0000902664-26-004830";
        const string untitledCount = "0000902664-26-004831";
        var stock = SeedIssuer();
        SeedCoverFact(stock, 2_347_568, new DateOnly(2026, 10, 29), new DateOnly(2026, 11, 2));
        Seed8K(
            stock,
            "0001193125-26-493784",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9),
            "2.01,3.02"
        );
        if (hasCountBearingFiling)
            Seed13DG(
                "0000902664-26-004833",
                "798528",
                new DateOnly(2026, 12, 11),
                new DateOnly(2026, 12, 9),
                32_162_338
            );
        Seed13DG(
            untitled,
            "798528",
            new DateOnly(2026, 12, 12),
            new DateOnly(2026, 12, 10),
            shares: null,
            classTitle: null
        );
        // No reader stores a count without a title; a row that had one would become eligible.
        Seed13DG(
            untitledCount,
            "798528",
            new DateOnly(2026, 12, 12),
            new DateOnly(2026, 12, 10),
            40_000_000,
            classTitle: null
        );
        await DbContext.SaveChangesAsync();
        var evidence = await BuildSut().GetCurrentSharesEvidence(stock);
        var postClosing = await BuildSut().GetPostClosingShareCounts([stock.Id]);
        var version = await BuildSut().ReadOwnershipInputsVersion(stock, CancellationToken.None);
        evidence.Shares.Should().Be(hasCountBearingFiling ? 32_162_338 : 2_347_568);

        // The same cover the count was read from, so only the stored count could matter.
        var cover = await System.IO.File.ReadAllBytesAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Holdings13DG",
                "sc13da-twoseas-aomc.xml"
            )
        );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetDocumentFileBytesBehindOthers(
                Arg.Any<string>(),
                Arg.Any<string>(),
                "primary_doc.xml",
                Arg.Any<CancellationToken>()
            )
            .Returns(cover);
        await new Schedule13DGClassTitleReplayService(
            new BeneficialOwnershipFilingDetailRepository(Fixture.CreateDbContext()),
            edgar,
            new Filing13DGXmlParser(),
            new Filing13DGTextParser(),
            new BeneficialOwnershipDetailWriter(
                ServiceScopeSubstitute.Create(
                    (typeof(EquiblesFinancialDbContext), Fixture.CreateDbContext())
                ),
                NullLogger<BeneficialOwnershipDetailWriter>()
            ),
            NullLogger<Schedule13DGClassTitleReplayService>()
        ).ReplayTitles(10, CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        var titles = await verify
            .Set<BeneficialOwnershipFiling>()
            .ToDictionaryAsync(row => row.AccessionNumber, row => row.SecuritiesClassTitle);
        titles[untitled].Should().Be("Common Stock, par value $0.0001 per share");
        titles[untitledCount].Should().BeNull();
        (await BuildSut().GetCurrentSharesEvidence(stock)).Should().Be(evidence);
        (await BuildSut().GetPostClosingShareCounts([stock.Id]))
            .Should()
            .BeEquivalentTo(postClosing);
        (await BuildSut().ReadOwnershipInputsVersion(stock, CancellationToken.None))
            .Should()
            .Be(version);
    }

    private SharesOutstandingProvider BuildSut(DateOnly? today = null) =>
        new(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new StockSplitRepository(DbContext),
            new FixedTimeProvider(today ?? Today),
            new BeneficialOwnershipFilingDetailRepository(DbContext),
            new DocumentRepository(DbContext),
            new EquityIssuerRepository(DbContext)
        );

    private sealed class FixedTimeProvider(DateOnly today) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() =>
            new(today.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    }

    private EquityIssuer SeedIssuer(
        string cik = "798528",
        string ticker = "AOMC",
        string cusip = null
    )
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: "American Ocean Minerals Corporation",
            Cik: cik,
            Cusip: cusip
        );
        if (!DbContext.Set<FinancialConcept>().Local.Contains(_coverCount))
            DbContext.Add(_coverCount);
        DbContext.Add(stock);
        return stock;
    }

    private void SeedCoverFact(
        EquityIssuer stock,
        long shares,
        DateOnly asOf,
        DateOnly filed,
        DocumentType form = null,
        string accession = "0001193125-26-400001"
    ) =>
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = stock.Id,
                FinancialConceptId = _coverCount.Id,
                Unit = "shares",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = asOf,
                PeriodEnd = asOf,
                Value = shares,
                Form = form ?? DocumentType.TenQ,
                FiledDate = filed,
                AccessionNumber = accession,
                DimensionsKey = "",
            }
        );

    private void SeedSheetFact(
        EquityIssuer stock,
        string tag,
        long shares,
        DateOnly asOf,
        DateOnly filed,
        string accession,
        int days = 0
    )
    {
        var concept =
            DbContext.Set<FinancialConcept>().Local.FirstOrDefault(known => known.Tag == tag)
            ?? DbContext
                .Add(new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = tag })
                .Entity;
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = stock.Id,
                FinancialConceptId = concept.Id,
                Unit = "shares",
                PeriodType = days == 0 ? FactPeriodType.Instant : FactPeriodType.Duration,
                PeriodStart = asOf.AddDays(-days),
                PeriodEnd = asOf,
                Value = shares,
                Form = DocumentType.TenQ,
                FiledDate = filed,
                AccessionNumber = accession,
                DimensionsKey = "",
            }
        );
    }

    private void Seed8K(
        EquityIssuer stock,
        string accession,
        DateOnly filed,
        DateOnly eventDate,
        string items
    ) =>
        DbContext.Add(
            new Document
            {
                EquityIssuerId = stock.Id,
                DocumentType = DocumentType.EightK,
                ReportingDate = filed,
                ReportingForDate = eventDate,
                AccessionNumber = accession,
                Items = items,
                Content = new File
                {
                    Name = "primary-doc",
                    Extension = "txt",
                    ContentType = "text/plain",
                    Size = 1,
                    FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
                },
            }
        );

    private void Seed13DG(
        string accession,
        string issuerCik,
        DateOnly filed,
        DateOnly? asOf,
        long? shares,
        string classTitle = "Common Stock, par value $0.0001 per share",
        string cusip = "028710101"
    ) =>
        DbContext.Add(
            new BeneficialOwnershipFiling
            {
                AccessionNumber = accession,
                FilingType = FilingType.Schedule13D,
                IsAmendment = true,
                FilingDate = filed,
                DateOfEvent = asOf,
                FilerCik = "1823138",
                IssuerCik = issuerCik,
                IssuerCusip = cusip,
                SecuritiesClassTitle = classTitle,
                IssuerSuppliedSharesOutstanding = shares,
                IssuerSuppliedSharesOutstandingAsOf = asOf,
                XmlParserVersion = 1,
            }
        );
}
