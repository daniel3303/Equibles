using System.IO.Compression;
using System.Text;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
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
public class ListedCusipTransferServiceTests : IAsyncLifetime
{
    private const string FundTicker = "XLF";
    private const string FundCusip = "81369Y605";
    private const string EarlierFundCusip = "81369Y704";
    private const string SiblingTicker = "XLE";
    private const string SiblingCusip = "81369Y506";
    private const string EarlierSecurityCusip = "550424105";
    private const string SponsorCusip = "857477103";
    private static readonly DateOnly Quarter = new(2026, 3, 31);

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];
    private Guid _sponsorId;
    private Guid _trustId;
    private Guid _holderId;
    private Guid _claimId;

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

    private async Task Seed(Doubt doubt)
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

        var listsAsPresentation = doubt == Doubt.SymbolIsTheListersPresentation;
        var trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: listsAsPresentation ? FundTicker : "XLBI",
            Name: "Sector Trust",
            Cik: "1064641",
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
            Cik: "1100663",
            ReferenceTickers: doubt == Doubt.SecondIssuerListsTheSymbol ? [FundTicker] : []
        );
        if (doubt == Doubt.SecondIssuerListsTheSymbol)
            // Two live listings of one symbol sit on different venues.
            UsEquityDirectory.GetOrAddListing(other, FundTicker).MarketIdentifierCode = "ARCX";

        _sponsorId = sponsor.Id;
        _trustId = trust.Id;
        var holder = new InstitutionalHolder { Cik = "0001000001", Name = "Sample Capital" };
        _holderId = holder.Id;

        await using var seed = FreshContext();
        seed.Set<EquityIssuer>().AddRange(sponsor, trust, other);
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
        await seed.SaveChangesAsync();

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

    private static FundSeries Series(Guid issuerId, string seriesId) =>
        new()
        {
            IdentityKey = $"cs:{issuerId}:{seriesId}",
            Slug = $"sector-fund-{seriesId.ToLowerInvariant()}",
            EquityIssuerId = issuerId,
            SeriesId = seriesId,
            SeriesName = "Sector Fund",
            ClassTickers = [FundTicker],
            LatestNportFilingId = Guid.NewGuid(),
            LatestReportPeriodDate = Quarter,
            LatestFilingDate = Quarter.AddDays(40),
        };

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

    private ListedCusipTransferService CreateService()
    {
        var context = FreshContext();
        return new ListedCusipTransferService(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), context),
                (typeof(EquityIssuerRepository), new EquityIssuerRepository(context))
            ),
            Substitute.For<ILogger<ListedCusipTransferService>>()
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
