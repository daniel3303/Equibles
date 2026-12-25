using System.IO.Compression;
using System.Text;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Pins the listed-CUSIP transfer on a sector fund's shape: the fund's symbol was first carried by
/// its sponsor, the fails archive recorded the fund's CUSIP there, and the directory later listed
/// the symbol under the fund's own trust. The claim and every position filed through it must
/// follow the listing, and nothing may move when the stored facts leave the owner in doubt.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public partial class ListedCusipTransferServiceTests : IAsyncLifetime
{
    private const string FundTicker = "XLF";
    private const string FundCusip = "81369Y605";
    private const string EarlierFundCusip = "81369Y704";
    private const string SiblingTicker = "XLE";
    private const string SiblingCusip = "81369Y506";
    private const string EarlierSecurityCusip = "550424105";
    private const string SponsorCusip = "857477103";
    private const string LaterFundCusip = "26923V431";
    private const string LetteredCusip = "81369YAB7";
    private const string TrustCik = "1064641";
    private const string OtherCik = "1100663";
    private const string TrustLei = "549300SECTORTRUST001";
    private const string SponsorLei = "549300SPONSORCORP001";
    private const string OtherLei = "549300OTHERTRUST0001";
    private static readonly DateOnly Quarter = new(2026, 3, 31);

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];
    private Guid _sponsorId;
    private Guid _trustId;
    private Guid _holderId;
    private Guid _claimId;
    private Guid _reporterId;
    private int _filings;

    public ListedCusipTransferServiceTests(ParadeDbFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>The ways the stored facts can leave the fund's owner in doubt.</summary>
    public enum Doubt
    {
        None,
        EarlierListingStillLive,
        EarlierListingWasReferenceListed,
        EarlierListingDelisted,
        EarlierIssuerNeverListedTheSymbol,
        SymbolIsTheEarlierIssuersPresentation,
        SecondIssuerListsTheSymbol,
        LiveListingIsNotAReferenceListing,
        SymbolIsTheListersPresentation,
        ListerHoldsItsOwnCusip,
        ListerCarriesNoSuchIssuerNumber,
        NoFundSeries,
        FundSeriesOfAnotherIssuer,
        TwoFundSeriesCarryTheSymbol,
    }

    [Fact]
    public async Task Transfer_MovesTheClaimAndItsPositionsToTheIssuerListingTheFund()
    {
        await Seed(Doubt.None);
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker, withManagerLeg: true);
        var stake = await SeedHolding(
            _sponsorId,
            FundCusip,
            FundTicker,
            filingType: FilingType.Schedule13G
        );
        var sponsorShares = await SeedHolding(_sponsorId, SponsorCusip, null);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 2, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        var moved = await Reload(fund);
        moved.EquityIssuerId.Should().Be(_trustId);
        moved.ListedTicker.Should().Be(FundTicker);
        moved.ManagerEntries.Should().ContainSingle().Which.ManagerName.Should().Be("Adviser");
        (await Reload(stake)).EquityIssuerId.Should().Be(_trustId);
        // The sponsor's own shares are its own security and stay.
        (await Reload(sponsorShares))
            .EquityIssuerId.Should()
            .Be(_sponsorId);
        await using var read = FreshContext();
        (await read.Set<AumQuarterlySnapshot>().SingleAsync(s => s.ReportDate == Quarter))
            .DirtyAt.Should()
            .NotBeNull();
    }

    [Fact]
    public async Task Transfer_MovesEveryCusipOfTheSymbolThatStatesTheTrustsIssuerNumber()
    {
        await Seed(Doubt.None);
        // A fund keeps its symbol when a reorganisation gives it a new CUSIP.
        var earlierClaim = await SeedClaim(_sponsorId, FundTicker, EarlierFundCusip);
        var current = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var earlier = await SeedHolding(
            _sponsorId,
            EarlierFundCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-3)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 2, 2, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await ClaimOwner(earlierClaim)).Should().Be(_trustId);
        (await Reload(current)).EquityIssuerId.Should().Be(_trustId);
        (await Reload(earlier)).EquityIssuerId.Should().Be(_trustId);
    }

    [Fact]
    public async Task Transfer_ClaimOfTheSecurityThatUsedTheSymbolBefore_StaysWithTheEarlierIssuer()
    {
        await Seed(Doubt.None);
        // A recycled symbol: the earlier issuer also holds the CUSIP of the security that traded
        // under it before the fund, whose issuer number the trust does not carry.
        var earlierClaim = await SeedClaim(_sponsorId, FundTicker, EarlierSecurityCusip);
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var earlierSecurity = await SeedHolding(
            _sponsorId,
            EarlierSecurityCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-12)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_trustId);
        (await ClaimOwner(earlierClaim)).Should().Be(_sponsorId);
        (await Reload(earlierSecurity)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_PositionTheListingIssuerAlreadyHolds_KeepsTheWholeFundWithTheEarlierIssuer()
    {
        await Seed(Doubt.None);
        var blocked = await SeedHolding(_sponsorId, FundCusip, FundTicker, shares: 5);
        var held = await SeedHolding(_trustId, null, FundTicker, shares: 9);
        var free = await SeedHolding(
            _sponsorId,
            FundCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-3)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        // Merging two stored rows would lose one, and moving the rest would split the filer.
        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 1));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(blocked)).EquityIssuerId.Should().Be(_sponsorId);
        (await Reload(held)).Shares.Should().Be(9);
        (await Reload(free)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_PositionStoredWithNoLabel_KeepsTheWholeFundWithTheEarlierIssuer()
    {
        await Seed(Doubt.None);
        // Stored while the symbol was the earlier issuer's presentation, so with no label.
        var unlabelled = await SeedHolding(_sponsorId, FundCusip, null);
        var labelled = await SeedHolding(
            _sponsorId,
            FundCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-3)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 1));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(unlabelled)).EquityIssuerId.Should().Be(_sponsorId);
        (await Reload(labelled)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_PositionStoredUnderAnotherLabel_KeepsTheWholeFundWithTheEarlierIssuer()
    {
        await Seed(Doubt.None);
        // A label a replay kept from before the claim named this symbol: left behind, the next
        // replay would file the position a second time under the listing issuer.
        var relabelled = await SeedHolding(_sponsorId, FundCusip, "XLFW");
        var labelled = await SeedHolding(
            _sponsorId,
            FundCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-3)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 1));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(relabelled)).EquityIssuerId.Should().Be(_sponsorId);
        (await Reload(labelled)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_ListingIssuerHoldsTheFiledCusipUnderAnotherLabel_KeepsTheWholeFundWithTheEarlierIssuer()
    {
        await Seed(Doubt.None);
        var moving = await SeedHolding(_sponsorId, FundCusip, FundTicker, shares: 5);
        // The unique index would take both rows; the next replay, which finds a stored position
        // by its CUSIP, would meet two and refuse the filing.
        var held = await SeedHolding(_trustId, FundCusip, "XLFW", shares: 9);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 1));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(moving)).EquityIssuerId.Should().Be(_sponsorId);
        (await Reload(held)).Shares.Should().Be(9);
    }

    [Fact]
    public async Task Transfer_ListingIssuerHoldsAnotherCusipOfTheSymbolUnderAnotherLabel_KeepsTheWholeFundWithTheEarlierIssuer()
    {
        await Seed(Doubt.None);
        var moving = await SeedHolding(_sponsorId, FundCusip, FundTicker, shares: 5);
        // A filing that reports the fund under both CUSIPs is stored as one position, so a replay
        // would find the moved row and this one and refuse the filing.
        await SeedClaim(_trustId, FundTicker, EarlierFundCusip);
        var held = await SeedHolding(_trustId, EarlierFundCusip, "XLFW", shares: 9);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 1));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(moving)).EquityIssuerId.Should().Be(_sponsorId);
        (await Reload(held)).Shares.Should().Be(9);
    }

    [Fact]
    public async Task Move_ListingIssuerGainedAClaimForTheSymbolAfterTheRead_LeavesTheFundForTheNextPass()
    {
        await Seed(Doubt.None);
        var moving = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var service = CreateService();
        var survey = await service.Read(CancellationToken.None);
        await SeedClaim(_trustId, FundTicker, EarlierFundCusip);

        var result = await service.Move(survey, CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(moving)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Move_ListingIssuersPositionLostItsLabelAfterTheRead_KeepsTheWholeFundWithTheEarlierIssuer()
    {
        await Seed(Doubt.None);
        var moving = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        // Under the fund's own label and another quarter it blocks nothing when the pass reads.
        var unlabelled = await SeedHolding(
            _trustId,
            FundCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-3)
        );
        var service = CreateService();
        var survey = await service.Read(CancellationToken.None);
        await using (var change = FreshContext())
        {
            await change
                .Set<InstitutionalHolding>()
                .Where(holding => holding.Id == unlabelled)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(holding => holding.ListedTicker, (string)null)
                );
        }

        var result = await service.Move(survey, CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 1));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(moving)).EquityIssuerId.Should().Be(_sponsorId);
        (await Reload(unlabelled)).EquityIssuerId.Should().Be(_trustId);
    }

    // Pins the transfer's side only: that a merge commits its audit row with the rows it moves is
    // the merge's own contract (EquityIssuerMergeManager.MergeCore).
    [Fact]
    public async Task Move_MergeRecordedOnTheEarlierIssuerAfterTheRead_LeavesTheFundForTheNextPass()
    {
        await Seed(Doubt.None);
        var labelled = await SeedHolding(
            _sponsorId,
            FundCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-3)
        );
        var service = CreateService();
        var survey = await service.Read(CancellationToken.None);
        // The merge brings a position under another label that the read could not have seen.
        var broughtIn = await SeedHolding(_sponsorId, FundCusip, "XLFW");
        await using (var seed = FreshContext())
        {
            seed.Set<EquityIssuerMerge>()
                .Add(
                    new EquityIssuerMerge
                    {
                        RetiredIssuerId = Guid.NewGuid(),
                        SurvivingIssuerId = _sponsorId,
                        EvidenceKind = "test",
                        RetiredIssuerJson = "{}",
                        ReportJson = "{}",
                        MergedBy = "test",
                        MergedAt = DateTime.UtcNow,
                    }
                );
            await seed.SaveChangesAsync();
        }

        var result = await service.Move(survey, CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(labelled)).EquityIssuerId.Should().Be(_sponsorId);
        // The next pass reads the position the merge brought and holds the fund back for it.
        var next = await CreateService().Transfer(CancellationToken.None);
        next.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 1));
        (await Reload(broughtIn)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_SymbolClaimedOnTwoEarlierIssuers_MovesBothTogether()
    {
        await Seed(Doubt.None);
        var adviserId = await SeedSecondEarlierIssuer();
        var adviserClaim = await SeedClaim(adviserId, FundTicker, EarlierFundCusip);
        var current = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var earlier = await SeedHolding(
            adviserId,
            EarlierFundCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-3)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 2, 2, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await ClaimOwner(adviserClaim)).Should().Be(_trustId);
        (await Reload(current)).EquityIssuerId.Should().Be(_trustId);
        (await Reload(earlier)).EquityIssuerId.Should().Be(_trustId);
    }

    [Fact]
    public async Task Transfer_TwoEarlierIssuersHoldTheSamePosition_MovesNeither()
    {
        await Seed(Doubt.None);
        var adviserId = await SeedSecondEarlierIssuer();
        var adviserClaim = await SeedClaim(adviserId, FundTicker, EarlierFundCusip);
        // One filer, one quarter, the fund under both CUSIPs: only one row can hold that key.
        var atSponsor = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var atAdviser = await SeedHolding(adviserId, EarlierFundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0, Failed: 1));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await ClaimOwner(adviserClaim)).Should().Be(adviserId);
        (await Reload(atSponsor)).EquityIssuerId.Should().Be(_sponsorId);
        (await Reload(atAdviser)).EquityIssuerId.Should().Be(adviserId);
    }

    [Fact]
    public async Task Transfer_PositionWhoseFilerSpelledTheCusipInLowerCase_MovesToo()
    {
        await Seed(Doubt.None);
        // A position keeps the filer's spelling; left behind, a replay would file it twice.
        var lowerCase = await SeedHolding(_sponsorId, FundCusip.ToLowerInvariant(), FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        var moved = await Reload(lowerCase);
        moved.EquityIssuerId.Should().Be(_trustId);
        moved.Cusip.Should().Be(FundCusip.ToLowerInvariant());
    }

    [Fact]
    public async Task Transfer_PositionStillWaitingForAPrice_RestartsItsRetryLadder()
    {
        await Seed(Doubt.None);
        var retriedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        // The retired listing has no price series, so the newest quarter sits pending on a rung.
        var waiting = await SeedHolding(
            _sponsorId,
            FundCusip,
            FundTicker,
            valuePending: true,
            retries: 2,
            retriedAt: retriedAt
        );
        // A settled row's stamp is the repair lanes' record of what they already decided.
        var settled = await SeedHolding(
            _sponsorId,
            FundCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-3),
            retries: 3,
            retriedAt: retriedAt
        );

        await CreateService().Transfer(CancellationToken.None);

        var due = await Reload(waiting);
        due.EquityIssuerId.Should().Be(_trustId);
        due.ValuePending.Should().BeTrue();
        due.ValueRetryCount.Should().Be(0);
        due.ValueLastRetryAt.Should().BeNull();
        var kept = await Reload(settled);
        kept.EquityIssuerId.Should().Be(_trustId);
        kept.ValueRetryCount.Should().Be(3);
        kept.ValueLastRetryAt.Should().Be(retriedAt);
    }

    [Fact]
    public async Task Transfer_ThenLabelConvergence_KeepsTheMovedPositionOnItsLabel()
    {
        await Seed(Doubt.None);
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var sponsorShares = await SeedHolding(_sponsorId, SponsorCusip, null);
        await CreateService().Transfer(CancellationToken.None);

        // The convergence pass runs right after the transfer in the same worker cycle.
        var context = FreshContext();
        await new HoldingLabelConvergenceService(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), context),
                (typeof(EquityIssuerRepository), new EquityIssuerRepository(context))
            ),
            Substitute.For<ILogger<HoldingLabelConvergenceService>>()
        ).Converge(CancellationToken.None);

        var moved = await Reload(fund);
        moved.EquityIssuerId.Should().Be(_trustId);
        moved.ListedTicker.Should().Be(FundTicker);
        var own = await Reload(sponsorShares);
        own.EquityIssuerId.Should().Be(_sponsorId);
        own.ListedTicker.Should().BeNull();
    }

    [Fact]
    public async Task Transfer_SecondPass_MovesNothing()
    {
        await Seed(Doubt.None);
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        await CreateService().Transfer(CancellationToken.None);

        var second = await CreateService().Transfer(CancellationToken.None);

        second.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await Reload(fund)).EquityIssuerId.Should().Be(_trustId);
    }

    [Fact]
    public async Task Transfer_ReplayOfAFilingImportedBeforeIt_UpdatesTheMovedPosition()
    {
        await Seed(Doubt.None);
        var importer = CreateImporter();
        using (var first = FundFilingArchive())
            (await importer.ImportDataSet(first, new DateOnly(2026, 1, 1), CancellationToken.None))
                .IsComplete.Should()
                .BeTrue();
        Guid storedId;
        await using (var before = FreshContext())
        {
            var stored = await before.Set<InstitutionalHolding>().AsNoTracking().SingleAsync();
            stored
                .EquityIssuerId.Should()
                .Be(_sponsorId, "the claim still files the fund under its sponsor");
            stored.ListedTicker.Should().Be(FundTicker);
            storedId = stored.Id;
        }

        await CreateService().Transfer(CancellationToken.None);

        await using (var resolve = FreshContext())
        {
            var stockRepo = new EquityIssuerRepository(resolve);
            var claims = await CusipResolution.Load(
                stockRepo,
                stockRepo.GetAll(),
                null,
                CancellationToken.None
            );
            var target = CusipResolution.Resolve(claims, [])[FundCusip];
            target.CommonStockId.Should().Be(_trustId);
            target.ListedTicker.Should().Be(FundTicker);
        }

        using (var replay = FundFilingArchive())
            (await importer.ImportDataSet(replay, new DateOnly(2026, 1, 1), CancellationToken.None))
                .IsComplete.Should()
                .BeTrue();

        // The replay finds the moved row under the listing issuer and writes to it: no second
        // position, no refusal queued for recovery.
        await using var verify = FreshContext();
        var position = await verify.Set<InstitutionalHolding>().AsNoTracking().SingleAsync();
        position.Id.Should().Be(storedId);
        position.EquityIssuerId.Should().Be(_trustId);
        position.ListedTicker.Should().Be(FundTicker);
        position.Shares.Should().Be(700);
        (await verify.Set<HoldingsImportFailure>().CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(Doubt.EarlierListingStillLive)]
    [InlineData(Doubt.EarlierListingWasReferenceListed)]
    [InlineData(Doubt.EarlierListingDelisted)]
    [InlineData(Doubt.EarlierIssuerNeverListedTheSymbol)]
    [InlineData(Doubt.SymbolIsTheEarlierIssuersPresentation)]
    [InlineData(Doubt.SecondIssuerListsTheSymbol)]
    [InlineData(Doubt.LiveListingIsNotAReferenceListing)]
    [InlineData(Doubt.SymbolIsTheListersPresentation)]
    [InlineData(Doubt.ListerHoldsItsOwnCusip)]
    [InlineData(Doubt.ListerCarriesNoSuchIssuerNumber)]
    [InlineData(Doubt.NoFundSeries)]
    [InlineData(Doubt.FundSeriesOfAnotherIssuer)]
    [InlineData(Doubt.TwoFundSeriesCarryTheSymbol)]
    public async Task Transfer_OwnerInDoubt_LeavesTheClaimAndItsPositions(Doubt doubt)
    {
        await Seed(doubt);
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_sponsorId);
        await using var read = FreshContext();
        (await read.Set<AumQuarterlySnapshot>().SingleAsync(s => s.ReportDate == Quarter))
            .DirtyAt.Should()
            .BeNull();
    }

    [Theory]
    [InlineData(Doubt.EarlierListingDelisted)]
    [InlineData(Doubt.EarlierListingWasReferenceListed)]
    [InlineData(Doubt.SymbolIsTheListersPresentation)]
    public async Task Transfer_HeldBackClaimDatedAfterTheEarlierHolder_MovesWithItsPositions(
        Doubt doubt
    )
    {
        // The guard holds the claim back because the earlier issuer once traded the symbol, or
        // the lister presents it. The claim starts after delisting for C, and on the
        // lister's recorded symbol start for D and G.
        await Seed(doubt);
        if (doubt != Doubt.EarlierListingDelisted)
        {
            await SeedSymbolStart(_trustId, FundTicker, new DateOnly(2025, 7, 1));
            // An archived start under a different ticker does not date this listing's current ticker.
            await SeedSymbolStart(
                _trustId,
                FundTicker,
                new DateOnly(2026, 8, 1),
                tickerAtStart: "OLD"
            );
        }
        await DateClaim(_claimId, new DateOnly(2025, 7, 1), new DateOnly(2026, 11, 13));
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_trustId);
    }

    [Fact]
    public async Task Transfer_RecycledSymbolOfADelistedSecurity_MovesTheFundAndKeepsTheSecuritysClaim()
    {
        // The earlier issuer's own security traded under the symbol until its delisting; the
        // fund's CUSIP first settles after both that and the security's last settlement.
        await Seed(Doubt.EarlierListingDelisted);
        var earlierClaim = await SeedClaim(_sponsorId, FundTicker, EarlierSecurityCusip);
        await DateClaim(earlierClaim, new DateOnly(2017, 6, 15), new DateOnly(2025, 6, 27));
        await DateClaim(_claimId, new DateOnly(2025, 7, 1), new DateOnly(2026, 11, 13));
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var earlierSecurity = await SeedHolding(
            _sponsorId,
            EarlierSecurityCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-15)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_trustId);
        (await ClaimOwner(earlierClaim)).Should().Be(_sponsorId);
        (await Reload(earlierSecurity)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Theory]
    [InlineData("2025-09-30", "2025-07-01")]
    [InlineData(null, "2025-07-01")]
    [InlineData("2025-05-30", "2025-06-02")]
    public async Task Transfer_HeldBackClaimTheEarlierStretchOverlapsOrLeavesUndated_LeavesBothClaims(
        string earlierThrough,
        string fundFrom
    )
    {
        // Overlapping the earlier security's last settlement, beside an undated earlier claim, or
        // starting before the delisting date: the dates do not show the fund came after.
        await Seed(Doubt.EarlierListingDelisted);
        var earlierClaim = await SeedClaim(_sponsorId, FundTicker, EarlierSecurityCusip);
        if (earlierThrough != null)
            await DateClaim(
                earlierClaim,
                new DateOnly(2017, 6, 15),
                DateOnly.Parse(earlierThrough)
            );
        await DateClaim(_claimId, DateOnly.Parse(fundFrom), new DateOnly(2026, 11, 13));
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await ClaimOwner(earlierClaim)).Should().Be(_sponsorId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_ClaimDatedBeforeTheListersSymbolStart_LeavesItWhereItIs()
    {
        // The lister presents the symbol and its cover page dates its use from 2025-08-01; a CUSIP
        // settling under the symbol before then traded while someone else held it.
        await Seed(Doubt.SymbolIsTheListersPresentation);
        await SeedSymbolStart(_trustId, FundTicker, new DateOnly(2025, 8, 1));
        await DateClaim(_claimId, new DateOnly(2025, 7, 1), new DateOnly(2026, 11, 13));
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_HeldBackClaimWithNoRecordedBoundary_LeavesItWhereItIs()
    {
        await Seed(Doubt.EarlierListingWasReferenceListed);
        await DateClaim(_claimId, new DateOnly(2025, 7, 1), new DateOnly(2026, 11, 13));
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Transfer_BitqClaims_DatesAllowTheNewCusipOnceItsIssuerNumberIsCorroborated(
        bool secondReporter
    )
    {
        // BITQ's recorded rows: 301505624 ends on 2025-10-27, and 09175C103 begins the next day.
        // One reporter gives the new number Bitwise's LEI. A second reporter, if present, lets
        // the dated claim cross the presentation guard under the existing issuer-number proof.
        var bitq = await SeedBitq();
        if (secondReporter)
            await SeedPortfolioReport("1500002", holdings: ("09175C103", "549300P1JHTWCPFC1N08"));
        var latest = await SeedHolding(
            bitq.EarlierTrustId,
            "09175C103",
            "BITQ",
            reportDate: new DateOnly(2025, 12, 31)
        );
        var earlier = await SeedHolding(
            bitq.EarlierTrustId,
            "301505624",
            "BITQ",
            reportDate: new DateOnly(2024, 4, 30)
        );
        var expectedOwner = secondReporter ? bitq.LaterTrustId : bitq.EarlierTrustId;
        var count = secondReporter ? 1 : 0;

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(count, count, count, 0));
        (await ClaimOwner(bitq.NewClaimId)).Should().Be(expectedOwner);
        (await Reload(latest)).EquityIssuerId.Should().Be(expectedOwner);
        (await ClaimOwner(bitq.OldClaimId)).Should().Be(bitq.EarlierTrustId);
        (await Reload(earlier)).EquityIssuerId.Should().Be(bitq.EarlierTrustId);
    }

    [Theory]
    [InlineData(false, "2026-06-16", false, true)]
    [InlineData(true, "2026-06-16", false, true)]
    [InlineData(false, "2024-01-02", false, false)]
    [InlineData(true, "2025-04-04", false, false)]
    [InlineData(false, null, false, false)]
    [InlineData(true, "2026-06-16", true, false)]
    public async Task Transfer_EndedFundsClaimCrossesTheListingGuardOnlyWithDisjointDates(
        bool beforeSync,
        string successorStarts,
        bool hasConflictingSecurity,
        bool moves
    )
    {
        // SPAX's closed CUSIP stops settling in April 2025. The successor first settles in
        // June 2026. Until the listing sync runs, the successor's old reference line is inactive.
        await Seed(Doubt.SecondIssuerListsTheSymbol, claim: false);
        await EndTrustSeriesAndRetireItsListing(retire: !beforeSync);
        var otherId = await IssuerByCik(OtherCik);
        await using (var seed = FreshContext())
        {
            var listing = await seed.Set<EquityListing>()
                .Include(row => row.Security)
                .SingleAsync(row =>
                    row.Ticker == FundTicker && row.Security.EquityIssuerId == otherId
                );
            listing.Active = !beforeSync;
            listing.IsReferenceListed = !beforeSync;
            listing.WasReferenceListed = true;
            if (hasConflictingSecurity)
                listing.Security.Cusip = "26923V431";
            await seed.SaveChangesAsync();
        }

        var closedClaim = await SeedClaim(otherId, FundTicker, FundCusip);
        var laterClaim = await SeedClaim(otherId, FundTicker, LaterFundCusip);
        await DateClaim(closedClaim, new DateOnly(2021, 6, 25), new DateOnly(2025, 4, 4));
        if (successorStarts != null)
            await DateClaim(
                laterClaim,
                DateOnly.Parse(successorStarts),
                new DateOnly(2026, 11, 13)
            );
        var closed = await SeedHolding(
            otherId,
            FundCusip,
            FundTicker,
            reportDate: new DateOnly(2025, 3, 31)
        );
        var later = await SeedHolding(otherId, LaterFundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        var count = moves ? 1 : 0;
        var closedOwner = moves ? _trustId : otherId;
        result.Should().Be(new ListedCusipTransferService.Result(count, count, count, 0));
        (await ClaimOwner(closedClaim)).Should().Be(closedOwner);
        (await Reload(closed)).EquityIssuerId.Should().Be(closedOwner);
        (await ClaimOwner(laterClaim)).Should().Be(otherId);
        (await Reload(later)).EquityIssuerId.Should().Be(otherId);
    }

    /// <summary>The ways a fund's annual reports can fail to place its symbol with the lister.</summary>
    public enum ReportDoubt
    {
        FiledByAnotherRegistrant,
        TwoSeriesNameTheSymbol,
        NewestReportNamesAnotherSymbol,
        OnlyASupersededReportNamesTheSymbol,
        AnotherRegistrantReportsTheSeriesForTheSamePeriod,
        TwoSeriesNameTheSymbolAndTwoRegistrantsReportOne,
        DirectoryGivesTheSymbolToAnotherIssuer,
    }

    /// <summary>Where the listing issuer states the LEI other funds' reports give the CUSIP.</summary>
    public enum LeiSource
    {
        AnnualReportOfTheFund,
        AnnualReportOfTheRegistrant,
        OwnPortfolioReport,
        OwnPortfolioReportFiledAsATrackedIssuer,
    }

    /// <summary>Where the symbol's series is read from when its registrant has since reported without it.</summary>
    public enum EndedSeries
    {
        NamedByTheDirectory,
        NamedByItsAnnualReport,
    }

    /// <summary>What shows a series its registrant's later report might seem to leave out is still there.</summary>
    public enum LiveSeries
    {
        InTheRegistrantsLaterReportToo,
        ChangedItsFiscalYearEnd,
        RegistrantReportedLessThanAYearLater,
        RegistrantReportedAnotherFiscalYearGroupSince,
        FiledAPortfolioReportSince,
    }

    /// <summary>The ways other funds' reports can fail to place an issuer number with the lister.</summary>
    public enum LeiDoubt
    {
        OneReportingRegistrant,
        OneRegistrantFiledUnderItsCikAndAsAnIssuer,
        LeiNobodyReportsAsItsOwn,
        LeiTwoRegistrantsReportAsTheirOwn,
        CusipAlsoGivenAnotherIssuersLei,
        IssuerNumberGivenToTwoRegistrants,
        OwnReportFiledByAnIssuerOfSeveralCiks,
        LeiNotTwentyCharacters,
    }

    [Fact]
    public async Task Transfer_SymbolTheFundClassDirectoryLeavesOut_MovesOnTheFundsNewestAnnualReport()
    {
        await Seed(Doubt.NoFundSeries);
        // The series named the symbol in every report; an earlier period alone proves nothing new.
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker, year: 2024);
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker);
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_trustId);
    }

    [Theory]
    [InlineData(ReportDoubt.FiledByAnotherRegistrant)]
    [InlineData(ReportDoubt.TwoSeriesNameTheSymbol)]
    [InlineData(ReportDoubt.NewestReportNamesAnotherSymbol)]
    [InlineData(ReportDoubt.OnlyASupersededReportNamesTheSymbol)]
    [InlineData(ReportDoubt.AnotherRegistrantReportsTheSeriesForTheSamePeriod)]
    [InlineData(ReportDoubt.TwoSeriesNameTheSymbolAndTwoRegistrantsReportOne)]
    [InlineData(ReportDoubt.DirectoryGivesTheSymbolToAnotherIssuer)]
    public async Task Transfer_AnnualReportsLeaveTheFundInDoubt_LeaveTheClaimAndItsPositions(
        ReportDoubt doubt
    )
    {
        await Seed(
            doubt == ReportDoubt.DirectoryGivesTheSymbolToAnotherIssuer
                ? Doubt.FundSeriesOfAnotherIssuer
                : Doubt.NoFundSeries
        );
        switch (doubt)
        {
            case ReportDoubt.FiledByAnotherRegistrant:
                await SeedAnnualReport(OtherCik, "S000006411", FundTicker);
                break;
            case ReportDoubt.TwoSeriesNameTheSymbol:
                // A closed fund's last report still names the symbol its successor trades under.
                await SeedAnnualReport(TrustCik, "S000006411", FundTicker, year: 2023);
                await SeedAnnualReport(TrustCik, "S000009999", FundTicker);
                break;
            case ReportDoubt.NewestReportNamesAnotherSymbol:
                await SeedAnnualReport(TrustCik, "S000006411", FundTicker, year: 2024);
                await SeedAnnualReport(TrustCik, "S000006411", SiblingTicker);
                break;
            case ReportDoubt.OnlyASupersededReportNamesTheSymbol:
                await SeedAnnualReport(TrustCik, "S000006411", FundTicker, superseded: true);
                await SeedAnnualReport(TrustCik, "S000006411", SiblingTicker);
                break;
            case ReportDoubt.AnotherRegistrantReportsTheSeriesForTheSamePeriod:
                // A report is superseded within its registrant only, so two registrants' reports
                // of one series and period both stand and neither is the newer.
                await SeedAnnualReport(TrustCik, "S000006411", FundTicker);
                await SeedAnnualReport(OtherCik, "S000006411", SiblingTicker);
                break;
            case ReportDoubt.TwoSeriesNameTheSymbolAndTwoRegistrantsReportOne:
                // The doubtful series still counts among those naming the symbol: dropping it
                // would leave the other as the only one.
                await SeedAnnualReport(TrustCik, "S000006411", FundTicker);
                await SeedAnnualReport(OtherCik, "S000006411", SiblingTicker);
                await SeedAnnualReport(TrustCik, "S000009999", FundTicker);
                break;
            default:
                // The directory names a series for the symbol, so the annual report is not asked.
                await SeedAnnualReport(TrustCik, "S000006411", FundTicker);
                break;
        }
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Theory]
    [InlineData(EndedSeries.NamedByTheDirectory)]
    [InlineData(EndedSeries.NamedByItsAnnualReport)]
    public async Task Transfer_SeriesItsRegistrantHasSinceReportedWithout_LeavesTheClaimAndItsPositions(
        EndedSeries ended
    )
    {
        // A fund that closed keeps its last annual report, and the directory may keep its
        // listing live: the trust holds the issuer number, and the symbol may by now be another
        // issuer's. The trust reported a later year without the series, so it proves nothing.
        var named = ended != EndedSeries.NamedByItsAnnualReport;
        await Seed(named ? Doubt.None : Doubt.NoFundSeries);
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker, year: 2024);
        await SeedAnnualReport(TrustCik, "S000006412", SiblingTicker);
        if (named)
            await SetLatestPortfolioReport("S000006411", new DateOnly(2025, 1, 31));
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Theory]
    [InlineData(LiveSeries.InTheRegistrantsLaterReportToo)]
    [InlineData(LiveSeries.ChangedItsFiscalYearEnd)]
    [InlineData(LiveSeries.RegistrantReportedLessThanAYearLater)]
    [InlineData(LiveSeries.RegistrantReportedAnotherFiscalYearGroupSince)]
    [InlineData(LiveSeries.FiledAPortfolioReportSince)]
    public async Task Transfer_SeriesNotShownToHaveEnded_MovesTheClaimAndItsPositions(
        LiveSeries live
    )
    {
        // The same trust and the same older portfolio report as the ended series; what differs
        // is only what the annual reports, or a later portfolio report, say of the series.
        await Seed(Doubt.None);
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker, year: 2024);
        await SetLatestPortfolioReport("S000006411", new DateOnly(2025, 1, 31));
        switch (live)
        {
            case LiveSeries.InTheRegistrantsLaterReportToo:
                await SeedAnnualReport(TrustCik, "S000006411", FundTicker);
                await SeedAnnualReport(TrustCik, "S000006412", SiblingTicker);
                break;
            case LiveSeries.ChangedItsFiscalYearEnd:
                // Its next report closes a short year, before its sibling's next October.
                await SeedAnnualReport(TrustCik, "S000006411", FundTicker, month: 6);
                await SeedAnnualReport(TrustCik, "S000006412", SiblingTicker);
                break;
            case LiveSeries.RegistrantReportedLessThanAYearLater:
                // A sibling's later fiscal year end is no report the series was due in.
                await SeedAnnualReport(TrustCik, "S000006412", SiblingTicker, month: 6);
                break;
            case LiveSeries.RegistrantReportedAnotherFiscalYearGroupSince:
                // A December group's report a year on names nothing of an October series: only its
                // own fiscal year's report was due to.
                await SeedAnnualReport(TrustCik, "S000006412", SiblingTicker, month: 12);
                break;
            default:
                // The annual report the series was due in never reached the store.
                await SeedAnnualReport(TrustCik, "S000006412", SiblingTicker);
                await SetLatestPortfolioReport("S000006411", Quarter);
                break;
        }
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_trustId);
    }

    [Fact]
    public async Task Transfer_SeriesWhoseNewestPortfolioReportIsFinal_LeavesTheClaimAndItsPositions()
    {
        // The same fund as the moving one, except that its last portfolio report says it closed.
        await Seed(Doubt.None);
        await MarkLatestPortfolioReportFinal("S000006411");
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_EndedFundsClaimLeftOnAnotherIssuer_ReturnsHomeWithItsPositions()
    {
        // SPAX's shape: the trust's fund closed and its retired listing kept the symbol, while
        // the fails archive recorded both the closed fund's CUSIP and the CUSIP of the fund that
        // took the symbol later on the issuer it parked the symbol on. Only the closed fund's
        // CUSIP states the trust's issuer number, so only it goes home.
        await Seed(Doubt.None);
        await EndTrustSeriesAndRetireItsListing();
        var laterClaim = await SeedClaim(_sponsorId, FundTicker, LaterFundCusip);
        var closed = await SeedHolding(
            _sponsorId,
            FundCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-15),
            withManagerLeg: true
        );
        var later = await SeedHolding(_sponsorId, LaterFundCusip, FundTicker);

        var first = await CreateService().Transfer(CancellationToken.None);
        var second = await CreateService().Transfer(CancellationToken.None);

        first.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        second.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        var home = await Reload(closed);
        home.EquityIssuerId.Should().Be(_trustId);
        home.ListedTicker.Should().Be(FundTicker);
        (await ClaimOwner(laterClaim)).Should().Be(_sponsorId);
        (await Reload(later)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_EndedFundsListingStillTrades_LeavesItsClaimWhereItIs()
    {
        // Until the reference sync retires the closed fund's listing, nothing proves the symbol
        // left it, so its claim waits where the archive recorded it.
        await Seed(Doubt.None);
        await EndTrustSeriesAndRetireItsListing(retire: false);
        var closed = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(closed)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_SymbolOfAnEndedFundListedByAnotherIssuersLiveFund_SendsEachClaimToItsOwnFund()
    {
        // CPII's shape: the fund-class directory still names only the closed series, the fund
        // trading under the symbol now is named by its own annual report, and the archive left
        // both funds' CUSIPs on one issuer. Each claim follows the issuer its number proves.
        await Seed(Doubt.SecondIssuerListsTheSymbol);
        await EndTrustSeriesAndRetireItsListing();
        var otherId = await IssuerByCik(OtherCik);
        await SeedAnnualReport(OtherCik, "S000009999", FundTicker);
        await SeedClaim(otherId, "OTHB", "26923V100");
        var laterClaim = await SeedClaim(_sponsorId, FundTicker, LaterFundCusip);
        var closed = await SeedHolding(
            _sponsorId,
            FundCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-15)
        );
        var later = await SeedHolding(_sponsorId, LaterFundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(2, 2, 2, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await Reload(closed)).EquityIssuerId.Should().Be(_trustId);
        (await ClaimOwner(laterClaim)).Should().Be(otherId);
        (await Reload(later)).EquityIssuerId.Should().Be(otherId);
    }

    [Fact]
    public async Task Transfer_ClaimBothTheEndedFundsIssuerAndTheLiveListerProve_MovesToNeither()
    {
        await Seed(Doubt.SecondIssuerListsTheSymbol);
        await EndTrustSeriesAndRetireItsListing();
        var otherId = await IssuerByCik(OtherCik);
        await SeedAnnualReport(OtherCik, "S000009999", FundTicker);
        // The live lister holds the trust's issuer number too, so the claim could be either's.
        await SeedClaim(otherId, "OTHB", "81369Y100");
        var closed = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(closed)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Theory]
    [InlineData(LeiSource.AnnualReportOfTheFund)]
    [InlineData(LeiSource.AnnualReportOfTheRegistrant)]
    [InlineData(LeiSource.OwnPortfolioReport)]
    [InlineData(LeiSource.OwnPortfolioReportFiledAsATrackedIssuer)]
    public async Task Transfer_TrustWhoseEveryClaimSitsElsewhere_MovesOnItsLeiInOtherFundsReports(
        LeiSource source
    )
    {
        await Seed(Doubt.ListerCarriesNoSuchIssuerNumber);
        switch (source)
        {
            case LeiSource.AnnualReportOfTheFund:
                await SeedAnnualReport(TrustCik, "S000006411", FundTicker, fundLei: TrustLei);
                break;
            case LeiSource.AnnualReportOfTheRegistrant:
                await SeedAnnualReport(TrustCik, "S000006411", FundTicker, registrantLei: TrustLei);
                break;
            case LeiSource.OwnPortfolioReport:
                await SeedPortfolioReport(TrustCik, seriesLei: TrustLei);
                break;
            default:
                await SeedPortfolioReport(null, issuerId: _trustId, seriesLei: TrustLei);
                break;
        }
        await SeedPortfolioReport("1500001", holdings: (FundCusip, TrustLei));
        // Filers spell an LEI in either case, and one may leave the field out.
        await SeedPortfolioReport(
            "1500002",
            holdings: [(FundCusip, TrustLei.ToLowerInvariant()), (FundCusip, null)]
        );
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_trustId);
    }

    [Fact]
    public async Task Transfer_ReportsNameOneFundOfTheTrust_MovesEveryFundOfItsIssuerNumberInOnePass()
    {
        // The trust's two funds were both recorded on the sponsor, so it holds no CUSIP at all.
        await Seed(Doubt.ListerCarriesNoSuchIssuerNumber, siblingParkedToo: true);
        var siblingClaim = await SeedClaim(_sponsorId, SiblingTicker, SiblingCusip);
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker, fundLei: TrustLei);
        // Other funds hold the sibling only; its CUSIP states the issuer number both funds share.
        await SeedPortfolioReport("1500001", holdings: (SiblingCusip, TrustLei));
        await SeedPortfolioReport("1500002", holdings: (SiblingCusip, TrustLei));
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var sibling = await SeedHolding(_sponsorId, SiblingCusip, SiblingTicker);

        var first = await CreateService().Transfer(CancellationToken.None);
        var second = await CreateService().Transfer(CancellationToken.None);

        first.Should().Be(new ListedCusipTransferService.Result(2, 2, 2, 0));
        second.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await ClaimOwner(siblingClaim)).Should().Be(_trustId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_trustId);
        (await Reload(sibling)).EquityIssuerId.Should().Be(_trustId);
    }

    [Theory]
    [InlineData(LeiDoubt.OneReportingRegistrant)]
    [InlineData(LeiDoubt.OneRegistrantFiledUnderItsCikAndAsAnIssuer)]
    [InlineData(LeiDoubt.LeiNobodyReportsAsItsOwn)]
    [InlineData(LeiDoubt.LeiTwoRegistrantsReportAsTheirOwn)]
    [InlineData(LeiDoubt.CusipAlsoGivenAnotherIssuersLei)]
    [InlineData(LeiDoubt.IssuerNumberGivenToTwoRegistrants)]
    [InlineData(LeiDoubt.OwnReportFiledByAnIssuerOfSeveralCiks)]
    [InlineData(LeiDoubt.LeiNotTwentyCharacters)]
    public async Task Transfer_OtherFundsReportsLeaveTheIssuerNumberInDoubt_LeaveTheClaimAndItsPositions(
        LeiDoubt doubt
    )
    {
        var severalCiks = doubt == LeiDoubt.OwnReportFiledByAnIssuerOfSeveralCiks;
        await Seed(
            Doubt.ListerCarriesNoSuchIssuerNumber,
            trustSecondaryCiks: severalCiks ? ["1064699"] : null
        );
        var lei = doubt == LeiDoubt.LeiNotTwentyCharacters ? "TRUST" : TrustLei;
        if (severalCiks)
            // A filing collected for a tracked issuer names no registrant; with two CIKs behind
            // the issuer, which of them stated the LEI is unknown.
            await SeedPortfolioReport(null, issuerId: _trustId, seriesLei: lei);
        else if (doubt != LeiDoubt.LeiNobodyReportsAsItsOwn)
            await SeedAnnualReport(TrustCik, "S000006411", FundTicker, fundLei: lei);
        if (doubt == LeiDoubt.LeiTwoRegistrantsReportAsTheirOwn)
            // A fund reorganised into another trust keeps its LEI, and its old CUSIPs with it.
            await SeedAnnualReport(OtherCik, "S000009999", "OTHF", fundLei: lei);
        await SeedPortfolioReport("1500001", holdings: (FundCusip, lei));
        switch (doubt)
        {
            case LeiDoubt.OneReportingRegistrant:
                await SeedPortfolioReport("1500001", holdings: (FundCusip, lei));
                break;
            case LeiDoubt.OneRegistrantFiledUnderItsCikAndAsAnIssuer:
                await SeedPortfolioReport(null, issuerId: _reporterId, holdings: (FundCusip, lei));
                break;
            case LeiDoubt.CusipAlsoGivenAnotherIssuersLei:
                await SeedAnnualReport("93751", "S000001111", "OTHF", registrantLei: SponsorLei);
                await SeedPortfolioReport("1500002", holdings: (FundCusip, lei));
                await SeedPortfolioReport("1500003", holdings: (FundCusip, SponsorLei));
                break;
            case LeiDoubt.IssuerNumberGivenToTwoRegistrants:
                // A fund that left for another trust kept its CUSIP, so the number names two
                // registrants and a claim under it could be either's.
                await SeedClaim(_sponsorId, SiblingTicker, SiblingCusip);
                await SeedAnnualReport("93751", "S000001111", "OTHF", registrantLei: SponsorLei);
                await SeedPortfolioReport(
                    "1500002",
                    holdings: [(FundCusip, lei), (SiblingCusip, SponsorLei)]
                );
                await SeedPortfolioReport("1500003", holdings: (SiblingCusip, SponsorLei));
                break;
            default:
                await SeedPortfolioReport("1500002", holdings: (FundCusip, lei));
                break;
        }
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_EarlierIssuersOwnStockUnderTheSymbol_StaysWhileTheProvenFundMoves()
    {
        await Seed(Doubt.ListerCarriesNoSuchIssuerNumber);
        // A recycled symbol: the earlier issuer's own stock traded under it before the fund, and
        // other funds report that stock with the earlier issuer's LEI.
        var stockClaim = await SeedClaim(_sponsorId, FundTicker, EarlierSecurityCusip);
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker, fundLei: TrustLei);
        await SeedAnnualReport("93751", "S000001111", "OTHF", registrantLei: SponsorLei);
        await SeedPortfolioReport(
            "1500001",
            holdings: [(FundCusip, TrustLei), (EarlierSecurityCusip, SponsorLei)]
        );
        await SeedPortfolioReport(
            "1500002",
            holdings: [(FundCusip, TrustLei), (EarlierSecurityCusip, SponsorLei)]
        );
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var stock = await SeedHolding(
            _sponsorId,
            EarlierSecurityCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-12)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_trustId);
        (await ClaimOwner(stockClaim)).Should().Be(_sponsorId);
        (await Reload(stock)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_SymbolPassedFromTheListersFundToAnotherIssuers_MovesTheListersFundAlone()
    {
        // The directory still lists the symbol under the trust whose fund used it first; the fund
        // another issuer trades under it now was recorded beside it. The proof is of the issuer,
        // so the trust's own earlier fund moves and the later fund stays where it was recorded.
        await Seed(Doubt.ListerCarriesNoSuchIssuerNumber, siblingParkedToo: true);
        var siblingClaim = await SeedClaim(_sponsorId, SiblingTicker, SiblingCusip);
        var laterClaim = await SeedClaim(_sponsorId, FundTicker, LaterFundCusip);
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker, fundLei: TrustLei);
        await SeedAnnualReport("93751", "S000001111", "OTHF", registrantLei: SponsorLei);
        // Nobody reports the closed fund itself; its sibling states the number both share.
        await SeedPortfolioReport(
            "1500001",
            holdings: [(SiblingCusip, TrustLei), (LaterFundCusip, SponsorLei)]
        );
        await SeedPortfolioReport(
            "1500002",
            holdings: [(SiblingCusip, TrustLei), (LaterFundCusip, SponsorLei)]
        );
        var earlier = await SeedHolding(
            _sponsorId,
            FundCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-12)
        );
        var later = await SeedHolding(_sponsorId, LaterFundCusip, FundTicker);

        var first = await CreateService().Transfer(CancellationToken.None);
        var second = await CreateService().Transfer(CancellationToken.None);

        first.Should().Be(new ListedCusipTransferService.Result(2, 2, 1, 0));
        second.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await ClaimOwner(siblingClaim)).Should().Be(_trustId);
        (await Reload(earlier)).EquityIssuerId.Should().Be(_trustId);
        (await ClaimOwner(laterClaim)).Should().Be(_sponsorId);
        (await Reload(later)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_NotesOfOneBankUnderTwoRecycledSymbols_MoveNeither()
    {
        // Two notes of the earlier issuer once traded under symbols the trust's funds use now.
        // They share an issuer number, so each would vouch for the other; other funds report one
        // of them with the bank's LEI and nobody reports the other.
        await Seed(Doubt.ListerCarriesNoSuchIssuerNumber, siblingParkedToo: true, claim: false);
        var first = await SeedClaim(_sponsorId, FundTicker, "22542D290");
        var second = await SeedClaim(_sponsorId, SiblingTicker, "22542D316");
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker, fundLei: TrustLei);
        await SeedAnnualReport("93751", "S000001111", "OTHF", registrantLei: SponsorLei);
        await SeedPortfolioReport("1500001", holdings: ("22542D290", SponsorLei));
        await SeedPortfolioReport("1500002", holdings: ("22542D290", SponsorLei));
        var firstNote = await SeedHolding(_sponsorId, "22542D290", FundTicker);
        var secondNote = await SeedHolding(_sponsorId, "22542D316", SiblingTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(first)).Should().Be(_sponsorId);
        (await ClaimOwner(second)).Should().Be(_sponsorId);
        (await Reload(firstNote)).EquityIssuerId.Should().Be(_sponsorId);
        (await Reload(secondNote)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transfer_IssuerNumberTheTrustHolds_MovesUnlessOtherFundsGiveTheClaimAnotherIssuer(
        bool givenTheTrust
    )
    {
        // However the trust holds the issuer number, the claim's own CUSIP must not be reported
        // as another issuer's: one report naming it with a LEI that is not the trust's keeps it.
        await Seed(Doubt.None);
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker, fundLei: TrustLei);
        await SeedAnnualReport("93751", "S000001111", "OTHF", registrantLei: SponsorLei);
        // A filer may spell the CUSIP in lower case; the report counts all the same.
        await SeedPortfolioReport(
            "1500001",
            holdings: (FundCusip.ToLowerInvariant(), givenTheTrust ? TrustLei : SponsorLei)
        );
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        var result = await CreateService().Transfer(CancellationToken.None);

        var moved = givenTheTrust ? 1 : 0;
        result.Should().Be(new ListedCusipTransferService.Result(moved, moved, moved, 0));
        (await ClaimOwner(_claimId)).Should().Be(givenTheTrust ? _trustId : _sponsorId);
        (await Reload(fund)).EquityIssuerId.Should().Be(givenTheTrust ? _trustId : _sponsorId);
    }

    [Theory]
    [InlineData("81369yAb7")]
    [InlineData("81369YaB7")]
    public async Task Transfer_ClaimReportedAsAnotherIssuersInMixedCase_StaysWhileTheFundMoves(
        string asFiled
    )
    {
        // Holdings keep the CUSIP as the filer typed it. A spelling that is neither all upper
        // nor all lower case still names the claim, so the report that gives it to the earlier
        // issuer keeps it there.
        await Seed(Doubt.None);
        var lettered = await SeedClaim(_sponsorId, FundTicker, LetteredCusip);
        await SeedAnnualReport("93751", "S000001111", "OTHF", registrantLei: SponsorLei);
        await SeedPortfolioReport("1500001", holdings: (asFiled, SponsorLei));
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var other = await SeedHolding(
            _sponsorId,
            LetteredCusip,
            FundTicker,
            reportDate: Quarter.AddMonths(-12)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await ClaimOwner(_claimId)).Should().Be(_trustId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_trustId);
        (await ClaimOwner(lettered)).Should().Be(_sponsorId);
        (await Reload(other)).EquityIssuerId.Should().Be(_sponsorId);
    }

    [Fact]
    public async Task Transfer_FundThatLeftTheTrust_LeavesTheIssuerNumberUnprovenForItsSiblingToo()
    {
        // The fund reorganised into another trust and kept its CUSIP: reports give it the old
        // trust's LEI and the new one's. The number then spans two trusts, so the sibling every
        // report gives the trust alone proves nothing either, on this pass or the next.
        await Seed(Doubt.ListerCarriesNoSuchIssuerNumber, siblingParkedToo: true);
        var siblingClaim = await SeedClaim(_sponsorId, SiblingTicker, SiblingCusip);
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker, fundLei: TrustLei);
        await SeedAnnualReport(OtherCik, "S000009999", "OTHF", fundLei: OtherLei);
        await SeedPortfolioReport(
            "1500001",
            holdings: [(SiblingCusip, TrustLei), (FundCusip, TrustLei)]
        );
        await SeedPortfolioReport(
            "1500002",
            holdings: [(SiblingCusip, TrustLei), (FundCusip, OtherLei)]
        );
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var sibling = await SeedHolding(_sponsorId, SiblingCusip, SiblingTicker);

        var first = await CreateService().Transfer(CancellationToken.None);
        var second = await CreateService().Transfer(CancellationToken.None);

        first.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        second.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await ClaimOwner(siblingClaim)).Should().Be(_sponsorId);
        (await Reload(sibling)).EquityIssuerId.Should().Be(_sponsorId);
        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_sponsorId);
    }

    private async Task Seed(
        Doubt doubt,
        bool siblingParkedToo = false,
        bool claim = true,
        List<string> trustSecondaryCiks = null
    )
    {
        var sponsor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: doubt == Doubt.SymbolIsTheEarlierIssuersPresentation ? FundTicker : "STT",
            Name: "Sponsor Corp",
            Cik: "93751",
            Cusip: SponsorCusip
        );
        if (doubt != Doubt.EarlierIssuerNeverListedTheSymbol)
        {
            // The directory's leftover: retired, never the fund's reference listing, no end date.
            var leftover = UsEquityDirectory.GetOrAddListing(sponsor, FundTicker);
            leftover.Active = doubt == Doubt.EarlierListingStillLive;
            leftover.WasReferenceListed = doubt == Doubt.EarlierListingWasReferenceListed;
            leftover.DelistedOn =
                doubt == Doubt.EarlierListingDelisted ? new DateOnly(2025, 6, 30) : null;
        }
        if (siblingParkedToo)
            UsEquityDirectory.GetOrAddListing(sponsor, SiblingTicker).Active = false;

        var listsAsPresentation = doubt == Doubt.SymbolIsTheListersPresentation;
        var trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: listsAsPresentation ? FundTicker : "XLBI",
            Name: "Sector Trust",
            Cik: TrustCik,
            SecondaryCiks: trustSecondaryCiks,
            ReferenceTickers: doubt == Doubt.LiveListingIsNotAReferenceListing
                ? [SiblingTicker]
                : [FundTicker, SiblingTicker]
        );
        var live = UsEquityDirectory.GetOrAddListing(trust, FundTicker);
        if (doubt == Doubt.ListerHoldsItsOwnCusip)
            live.Security.Cusip = EarlierFundCusip;

        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OTHR",
            Name: "Other Trust",
            Cik: OtherCik,
            ReferenceTickers: doubt == Doubt.SecondIssuerListsTheSymbol ? [FundTicker] : []
        );
        if (doubt == Doubt.SecondIssuerListsTheSymbol)
            // Two live listings of one symbol sit on different venues.
            UsEquityDirectory.GetOrAddListing(other, FundTicker).MarketIdentifierCode = "ARCX";

        // A fund that files its portfolio reports as a tracked issuer, with no registrant CIK;
        // the directory may store an issuer's CIK zero-padded.
        var reporter = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "RPTR",
            Name: "Reporting Fund",
            Cik: "0001500001"
        );
        _sponsorId = sponsor.Id;
        _trustId = trust.Id;
        _reporterId = reporter.Id;
        var holder = new InstitutionalHolder { Cik = "0001000001", Name = "Sample Capital" };
        _holderId = holder.Id;

        await using var seed = FreshContext();
        seed.Set<EquityIssuer>().AddRange(sponsor, trust, other, reporter);
        seed.Set<InstitutionalHolder>().Add(holder);
        seed.Set<AumQuarterlySnapshot>().Add(new AumQuarterlySnapshot { ReportDate = Quarter });
        if (doubt != Doubt.NoFundSeries)
            seed.Set<FundSeries>()
                .Add(
                    Series(
                        doubt == Doubt.FundSeriesOfAnotherIssuer ? other.Id : trust.Id,
                        "S000006411"
                    )
                );
        if (doubt == Doubt.TwoFundSeriesCarryTheSymbol)
            seed.Set<FundSeries>().Add(Series(other.Id, "S000009999"));
        if (siblingParkedToo)
            seed.Set<FundSeries>().Add(Series(trust.Id, "S000006412", SiblingTicker));
        await seed.SaveChangesAsync();

        if (claim)
            _claimId = await SeedClaim(_sponsorId, FundTicker, FundCusip);
        // The trust's correctly filed sibling fund: its CUSIP states the trust's issuer number.
        if (doubt != Doubt.ListerCarriesNoSuchIssuerNumber)
            await SeedClaim(_trustId, SiblingTicker, SiblingCusip);
    }

    // A second issuer the directory once parked the symbol on, with the same leftover listing.
    private async Task<Guid> SeedSecondEarlierIssuer()
    {
        var adviser = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ADVR",
            Name: "Adviser Corp",
            Cik: "1000002"
        );
        var leftover = UsEquityDirectory.GetOrAddListing(adviser, FundTicker);
        leftover.Active = false;
        await using var seed = FreshContext();
        seed.Set<EquityIssuer>().Add(adviser);
        await seed.SaveChangesAsync();
        return adviser.Id;
    }

    private static FundSeries Series(Guid issuerId, string seriesId, string ticker = FundTicker) =>
        new()
        {
            IdentityKey = $"cs:{issuerId}:{seriesId}",
            Slug = $"sector-fund-{seriesId.ToLowerInvariant()}",
            EquityIssuerId = issuerId,
            SeriesId = seriesId,
            SeriesName = "Sector Fund",
            ClassTickers = [ticker],
            LatestNportFilingId = Guid.NewGuid(),
            LatestReportPeriodDate = Quarter,
            LatestFilingDate = Quarter.AddDays(40),
        };

    // One fund's row in a registrant's N-CEN annual report, with the exchange ticker it states.
    private async Task SeedAnnualReport(
        string registrantCik,
        string seriesId,
        string ticker,
        int year = 2025,
        bool superseded = false,
        string fundLei = null,
        string registrantLei = null,
        int month = 10
    )
    {
        var accession = $"0002000000-26-{++_filings:D6}";
        var period = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        var report = new NCenRegistrantReport
        {
            AccessionNumber = accession,
            RegistrantCik = registrantCik,
            RegistrantLei = registrantLei,
            FilingDate = period.AddDays(70),
            ReportEndingPeriod = period,
            DataSetYear = year + 1,
            DataSetQuarter = 1,
        };
        var fund = new NCenFundReport
        {
            FundId = $"{accession}:{seriesId}",
            SeriesId = seriesId,
            FundLei = fundLei,
            RegistrantCik = registrantCik,
            AccessionNumber = accession,
            FilingDate = report.FilingDate,
            ReportEndingPeriod = period,
            IsSuperseded = superseded,
        };
        fund.ExchangeListings.Add(
            new NCenFundExchangeListing { Exchange = "ARCX", Ticker = ticker }
        );
        report.Funds.Add(fund);
        await using var seed = FreshContext();
        seed.Set<NCenRegistrantReport>().Add(report);
        await seed.SaveChangesAsync();
    }

    // The trust's fund closed: its registrant reported a later year without it, and the
    // reference sync retired its listing with the date of its last report.
    private async Task EndTrustSeriesAndRetireItsListing(bool retire = true)
    {
        var lastReport = new DateOnly(2025, 1, 31);
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker, year: 2024);
        await SeedAnnualReport(TrustCik, "S000006412", SiblingTicker);
        await SetLatestPortfolioReport("S000006411", lastReport);
        if (!retire)
            return;
        await using var seed = FreshContext();
        var listing = await seed.Set<EquityListing>()
            .SingleAsync(listing =>
                listing.Ticker == FundTicker && listing.Security.EquityIssuerId == _trustId
            );
        listing.IsReferenceListed = false;
        listing.IsDirectoryListed = false;
        listing.Active = false;
        listing.DelistedOn = lastReport;
        await seed.SaveChangesAsync();
    }

    private async Task MarkLatestPortfolioReportFinal(string seriesId)
    {
        var filing = new NportFiling
        {
            RegistrantCik = TrustCik,
            AccessionNumber = $"0003000000-26-{++_filings:D6}",
            FilingDate = Quarter.AddDays(55),
            ReportPeriodDate = Quarter,
            ReportPeriodEnd = Quarter,
            SeriesId = seriesId,
            IsFinalFiling = true,
        };
        await using var seed = FreshContext();
        seed.Set<NportFiling>().Add(filing);
        await seed.SaveChangesAsync();
        await seed.Set<FundSeries>()
            .Where(series => series.SeriesId == seriesId)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(series => series.LatestNportFilingId, filing.Id)
            );
    }

    private async Task<Guid> IssuerByCik(string cik)
    {
        await using var read = FreshContext();
        return await read.Set<EquityIssuer>()
            .Where(issuer => issuer.Cik == cik)
            .Select(issuer => issuer.Id)
            .SingleAsync();
    }

    // The date of the newest portfolio report the fund-class directory holds for a series.
    private async Task SetLatestPortfolioReport(string seriesId, DateOnly date)
    {
        await using var seed = FreshContext();
        await seed.Set<FundSeries>()
            .Where(series => series.SeriesId == seriesId)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(series => series.LatestReportPeriodDate, date)
            );
    }

    // One N-PORT report: filed under a registrant's CIK, or by a tracked issuer when the CIK is
    // null, naming each holding's CUSIP with the LEI the filer gives its issuer.
    private async Task SeedPortfolioReport(
        string registrantCik,
        Guid? issuerId = null,
        string seriesLei = null,
        params (string Cusip, string Lei)[] holdings
    )
    {
        var filing = new NportFiling
        {
            RegistrantCik = registrantCik,
            EquityIssuerId = issuerId,
            AccessionNumber = $"0003000000-26-{++_filings:D6}",
            FilingDate = Quarter.AddDays(55),
            ReportPeriodDate = Quarter,
            ReportPeriodEnd = Quarter,
            SeriesId = $"S9{_filings:D8}",
            SeriesLei = seriesLei,
        };
        filing.Holdings.AddRange(
            holdings.Select(holding => new NportHolding
            {
                Name = "Held Fund",
                Cusip = holding.Cusip,
                Lei = holding.Lei,
                Balance = 10,
                Units = "NS",
                ValueUsd = 400,
            })
        );
        await using var seed = FreshContext();
        seed.Set<NportFiling>().Add(filing);
        await seed.SaveChangesAsync();
    }

    // The settlement dates the listed-CUSIP sweep reads from the fails archive.
    private async Task DateClaim(Guid claimId, DateOnly first, DateOnly last)
    {
        await using var seed = FreshContext();
        await seed.Set<EquityListingCusipEvidence>()
            .Where(claim => claim.Id == claimId)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(claim => claim.FirstSettledOn, first)
                    .SetProperty(claim => claim.LastSettledOn, last)
            );
    }

    private async Task SeedSymbolStart(
        Guid issuerId,
        string ticker,
        DateOnly startsOn,
        string tickerAtStart = null
    )
    {
        await using var seed = FreshContext();
        var listingId = await seed.Set<EquityListing>()
            .Where(listing =>
                listing.Ticker == ticker && listing.Security.EquityIssuerId == issuerId
            )
            .Select(listing => listing.Id)
            .SingleAsync();
        seed.Set<EquityListingSymbolStart>()
            .Add(
                new EquityListingSymbolStart
                {
                    EquityListingId = listingId,
                    Ticker = tickerAtStart ?? ticker,
                    StartsOn = startsOn,
                    EvidenceSource = "cover-page",
                }
            );
        await seed.SaveChangesAsync();
    }

    private sealed record Bitq(
        Guid EarlierTrustId,
        Guid LaterTrustId,
        Guid OldClaimId,
        Guid NewClaimId
    );

    // BITQ as production records it on 2026-12-09, with the claims' archive dates.
    private async Task<Bitq> SeedBitq()
    {
        var earlierTrust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ETCT",
            Name: "Exchange Traded Concepts Trust",
            Cik: "1452937"
        );
        UsEquityDirectory.GetOrAddListing(earlierTrust, "BITQ").Active = false;
        var laterTrust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BITQ",
            Name: "Bitwise Funds Trust",
            Cik: "1928561",
            ReferenceTickers: ["BITQ"]
        );
        // Files its fund's portfolio reports as a tracked issuer, with no registrant CIK.
        var reporter = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NLFT",
            Name: "Northern Lights Fund Trust III",
            Cik: "1537140"
        );
        var holder = new InstitutionalHolder { Cik = "0001000001", Name = "Sample Capital" };
        _holderId = holder.Id;
        await using (var seed = FreshContext())
        {
            seed.Set<EquityIssuer>().AddRange(earlierTrust, laterTrust, reporter);
            seed.Set<InstitutionalHolder>().Add(holder);
            seed.Set<FundSeries>().Add(Series(laterTrust.Id, "S000093581", "BITQ"));
            await seed.SaveChangesAsync();
        }

        var oldClaim = await SeedClaim(earlierTrust.Id, "BITQ", "301505624");
        var newClaim = await SeedClaim(earlierTrust.Id, "BITQ", "09175C103");
        await DateClaim(oldClaim, new DateOnly(2021, 5, 14), new DateOnly(2025, 10, 27));
        await DateClaim(newClaim, new DateOnly(2025, 10, 28), new DateOnly(2026, 11, 12));
        await SeedAnnualReport(
            "1928561",
            "S000093581",
            "BITQ",
            registrantLei: "549300P1JHTWCPFC1N08"
        );
        await SeedPortfolioReport(
            null,
            reporter.Id,
            holdings: ("09175C103", "549300P1JHTWCPFC1N08")
        );
        return new Bitq(earlierTrust.Id, laterTrust.Id, oldClaim, newClaim);
    }

    private async Task<Guid> SeedClaim(Guid issuerId, string ticker, string cusip)
    {
        var claim = new EquityListingCusipEvidence
        {
            EquityIssuerId = issuerId,
            ListedTicker = ticker,
            Cusip = cusip,
        };
        await using var seed = FreshContext();
        seed.Set<EquityListingCusipEvidence>().Add(claim);
        await seed.SaveChangesAsync();
        return claim.Id;
    }

    private async Task<Guid> SeedHolding(
        Guid issuerId,
        string cusip,
        string listedTicker,
        long shares = 3,
        DateOnly? reportDate = null,
        FilingType filingType = FilingType.Form13F,
        bool withManagerLeg = false,
        bool valuePending = false,
        int retries = 0,
        DateTime? retriedAt = null
    )
    {
        var date = reportDate ?? Quarter;
        var holding = new InstitutionalHolding
        {
            InstitutionalHolderId = _holderId,
            EquityIssuerId = issuerId,
            FilingDate = date.AddDays(40),
            ReportDate = date,
            Shares = shares,
            Value = valuePending ? 0 : shares * 40,
            ValuePending = valuePending,
            ValueRetryCount = retries,
            ValueLastRetryAt = retriedAt,
            ShareType = ShareType.Shares,
            FilingType = filingType,
            Cusip = cusip,
            ListedTicker = listedTicker,
            AccessionNumber = "0001000001-26-000001",
        };
        if (withManagerLeg)
            holding.ManagerEntries.Add(
                new HoldingManagerEntry
                {
                    ManagerNumber = 1,
                    ManagerName = "Adviser",
                    Shares = shares,
                    Value = shares * 40,
                }
            );
        await using var seed = FreshContext();
        seed.Set<InstitutionalHolding>().Add(holding);
        await seed.SaveChangesAsync();
        return holding.Id;
    }

    private ListedCusipTransferService CreateService(params IListedCusipTransferVeto[] vetoes)
    {
        var context = FreshContext();
        return new ListedCusipTransferService(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), context),
                (typeof(EquityIssuerRepository), new EquityIssuerRepository(context))
            ),
            Substitute.For<ILogger<ListedCusipTransferService>>(),
            HoldingsCorpusCoverage.Default,
            new HoldingsRealtimeReplaySignal(),
            vetoes
        );
    }

    private HoldingsImportService CreateImporter()
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var context = FreshContext();
                var provider = Substitute.For<IServiceProvider>();
                provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(context);
                provider
                    .GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(context));
                provider
                    .GetService(typeof(InstitutionalHolderRepository))
                    .Returns(new InstitutionalHolderRepository(context));
                provider
                    .GetService(typeof(InstitutionalHoldingRepository))
                    .Returns(new InstitutionalHoldingRepository(context));
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(provider);
                return scope;
            });
        var prices = Substitute.For<IStockPriceProvider>();
        prices
            .GetClosingPrices(
                Arg.Any<IEnumerable<(Guid, string, DateOnly)>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    new Dictionary<(Guid, string, DateOnly), decimal>
                    {
                        [(_sponsorId, FundTicker, Quarter)] = 50m,
                        [(_trustId, FundTicker, Quarter)] = 50m,
                    }
                )
            );
        return new HoldingsImportService(
            scopeFactory,
            Substitute.For<ILogger<HoldingsImportService>>(),
            Options.Create(new WorkerOptions()),
            prices,
            Substitute.For<MassTransit.IBus>()
        );
    }

    // One 13F reporting the fund under its CUSIP, as the SEC data set states it.
    private static ZipArchive FundFilingArchive()
    {
        (string Name, string Body)[] entries =
        [
            (
                "SUBMISSION.tsv",
                "SUBMISSIONTYPE\tACCESSION_NUMBER\tFILING_DATE\tPERIODOFREPORT\tCIK\n"
                    + "13F-HR\tACC-301\t2026-05-08\t2026-03-31\t0001000001\n"
            ),
            (
                "COVERPAGE.tsv",
                "ACCESSION_NUMBER\tISAMENDMENT\tFILINGMANAGER_NAME\tFILINGMANAGER_CITY\tFILINGMANAGER_STATEORCOUNTRY\tFORM13FFILENUMBER\tCRDNUMBER\n"
                    + "ACC-301\tN\tSample Capital\tOmaha\tNE\t028-12345\t12345\n"
            ),
            (
                "INFOTABLE.tsv",
                "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMT\tSSHPRNAMTTYPE\tPUTCALL\tINVESTMENTDISCRETION\tVOTING_AUTH_SOLE\tVOTING_AUTH_SHARED\tVOTING_AUTH_NONE\tTITLEOFCLASS\tOTHERMANAGER\n"
                    + $"ACC-301\t{FundCusip}\t700\tSH\t\tSOLE\t700\t0\t0\tSBI\t\n"
            ),
        ];
        var buffer = new MemoryStream();
        using (var writer = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, body) in entries)
            {
                using var stream = writer.CreateEntry(name).Open();
                var bytes = Encoding.UTF8.GetBytes(body);
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        buffer.Position = 0;
        return new ZipArchive(buffer, ZipArchiveMode.Read);
    }

    private EquiblesFinancialDbContext FreshContext()
    {
        var context = _fixture.CreateDbContext();
        _contexts.Add(context);
        return context;
    }

    private async Task<Guid> ClaimOwner(Guid claimId)
    {
        await using var read = FreshContext();
        return await read.Set<EquityListingCusipEvidence>()
            .Where(claim => claim.Id == claimId)
            .Select(claim => claim.EquityIssuerId)
            .SingleAsync();
    }

    private async Task<InstitutionalHolding> Reload(Guid id)
    {
        await using var read = FreshContext();
        return await read.Set<InstitutionalHolding>().AsNoTracking().SingleAsync(h => h.Id == id);
    }
}
