using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Pins the transfer of a CUSIP a retired issuer's own security holds: the issuer was made for a
/// fund's symbol before the fund's trust was known, the fails archive stamped the fund's CUSIP on
/// its security, and the trust's listing later started as a fresh security with none. The CUSIP
/// and its unlabelled positions move to the trust's listing; nothing moves on any doubt.
/// </summary>
public partial class ListedCusipTransferServiceTests
{
    private const string LeftoverTicker = "QFND";
    private const string LeftoverCusip = "98765Z101";
    private const string ListerSiblingTicker = "QSIB";
    private const string ListerSiblingCusip = "98765Z200";
    private const string ListerOtherCusip = "98765Z309";
    private const string LeftoverOtherCusip = "12345Q101";
    private const string ListerCik = "1777001";
    private static readonly DateOnly SpanFrom = new(2025, 1, 2);
    private static readonly DateOnly SpanThrough = new(2026, 3, 31);

    private Guid _leftoverId;
    private Guid _listerId;

    /// <summary>The ways the stored facts can leave a retired security's CUSIP in doubt.</summary>
    public enum RetiredDoubt
    {
        None,
        SourceDelisted,
        SourceWasReferenceListed,
        SourceIssuerStillLive,
        SourceHasAnIsin,
        CusipFailsItsCheckDigit,
        CusipClaimedForAnotherSymbol,
        NoFailsRecordPairsTheSymbol,
        FailsRecordBeforeTheSymbolStart,
        ReceiverLacksTheIssuerNumber,
        DestinationIsItsIssuersPresentation,
        DestinationHasAnIsin,
        DestinationIsNotAReferenceListing,
        DestinationSymbolAlreadyClaimed,
        TwoFundSeriesCarryTheSymbol,
        CusipReportedWithAnotherIssuersLei,
        TwoRetiredSecuritiesCarryTheSymbol,
        SourceDelistedTheSymbolOnAnotherListing,
        SourceRetirementRecordForTheSymbol,
        SourceSecurityHasASecondUsListing,
        CusipOffTheMainListing,
        CusipOnAnotherSecurity,
        CusipAliased,
        FailsRecordForAnotherSymbol,
        FailsRecordForAnotherCusip,
        DestinationHasACusip,
        TwoLiveDestinationIssuers,
        DestinationListingInactive,
        TwoActiveListingsOnTheDestination,
        OnlySeriesBelongsToAnotherIssuer,
        SeriesEnded,
        TwinLeftoverWithAnIsin,
        TwinLeftoverWithoutFailsPairing,
    }

    [Fact]
    public async Task Transfer_RetiredSecurityHoldingTheFundsCusip_MovesItAsADatedClaimAndRelabelsItsPositions()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        var retriedAt = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var fund = await SeedHolding(
            _leftoverId,
            LeftoverCusip,
            null,
            withManagerLeg: true,
            valuePending: true,
            retries: 4,
            retriedAt: retriedAt
        );
        var stake = await SeedHolding(
            _leftoverId,
            LeftoverCusip.ToLowerInvariant(),
            null,
            filingType: FilingType.Schedule13G
        );
        // Another CUSIP stored on the same retired issuer is another security and stays.
        var other = await SeedHolding(
            _leftoverId,
            LeftoverOtherCusip,
            null,
            reportDate: Quarter.AddMonths(-3)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 2, 0));
        (await SecurityCusip(_leftoverId, LeftoverTicker)).Should().BeNull();
        await using (var read = FreshContext())
        {
            var claim = await read.Set<EquityListingCusipEvidence>()
                .SingleAsync(row => row.Cusip == LeftoverCusip);
            claim.EquityIssuerId.Should().Be(_listerId);
            claim.ListedTicker.Should().Be(LeftoverTicker);
            claim.FirstSettledOn.Should().Be(SpanFrom);
            claim.LastSettledOn.Should().Be(SpanThrough);
            (await read.Set<AumQuarterlySnapshot>().SingleAsync(s => s.ReportDate == Quarter))
                .DirtyAt.Should()
                .NotBeNull();
        }
        var moved = await Reload(fund);
        moved.EquityIssuerId.Should().Be(_listerId);
        moved.ListedTicker.Should().Be(LeftoverTicker);
        moved.ManagerEntries.Should().ContainSingle().Which.ManagerName.Should().Be("Adviser");
        moved.Shares.Should().Be(3);
        moved.ValuePending.Should().BeTrue();
        moved.ValueRetryCount.Should().Be(0);
        moved.ValueLastRetryAt.Should().BeNull();
        var movedStake = await Reload(stake);
        movedStake.EquityIssuerId.Should().Be(_listerId);
        movedStake.ListedTicker.Should().Be(LeftoverTicker);
        movedStake.Cusip.Should().Be(LeftoverCusip.ToLowerInvariant());
        var kept = await Reload(other);
        kept.EquityIssuerId.Should().Be(_leftoverId);
        kept.ListedTicker.Should().BeNull();
    }

    [Theory]
    [InlineData(RetiredDoubt.SourceDelisted)]
    [InlineData(RetiredDoubt.SourceWasReferenceListed)]
    [InlineData(RetiredDoubt.SourceIssuerStillLive)]
    [InlineData(RetiredDoubt.SourceHasAnIsin)]
    [InlineData(RetiredDoubt.CusipFailsItsCheckDigit)]
    [InlineData(RetiredDoubt.CusipClaimedForAnotherSymbol)]
    [InlineData(RetiredDoubt.NoFailsRecordPairsTheSymbol)]
    [InlineData(RetiredDoubt.FailsRecordBeforeTheSymbolStart)]
    [InlineData(RetiredDoubt.ReceiverLacksTheIssuerNumber)]
    [InlineData(RetiredDoubt.DestinationIsItsIssuersPresentation)]
    [InlineData(RetiredDoubt.DestinationHasAnIsin)]
    [InlineData(RetiredDoubt.DestinationIsNotAReferenceListing)]
    [InlineData(RetiredDoubt.DestinationSymbolAlreadyClaimed)]
    [InlineData(RetiredDoubt.TwoFundSeriesCarryTheSymbol)]
    [InlineData(RetiredDoubt.CusipReportedWithAnotherIssuersLei)]
    [InlineData(RetiredDoubt.TwoRetiredSecuritiesCarryTheSymbol)]
    [InlineData(RetiredDoubt.SourceDelistedTheSymbolOnAnotherListing)]
    [InlineData(RetiredDoubt.SourceRetirementRecordForTheSymbol)]
    [InlineData(RetiredDoubt.SourceSecurityHasASecondUsListing)]
    [InlineData(RetiredDoubt.CusipOffTheMainListing)]
    [InlineData(RetiredDoubt.CusipOnAnotherSecurity)]
    [InlineData(RetiredDoubt.CusipAliased)]
    [InlineData(RetiredDoubt.FailsRecordForAnotherSymbol)]
    [InlineData(RetiredDoubt.FailsRecordForAnotherCusip)]
    [InlineData(RetiredDoubt.DestinationHasACusip)]
    [InlineData(RetiredDoubt.TwoLiveDestinationIssuers)]
    [InlineData(RetiredDoubt.DestinationListingInactive)]
    [InlineData(RetiredDoubt.TwoActiveListingsOnTheDestination)]
    [InlineData(RetiredDoubt.OnlySeriesBelongsToAnotherIssuer)]
    [InlineData(RetiredDoubt.SeriesEnded)]
    [InlineData(RetiredDoubt.TwinLeftoverWithAnIsin)]
    [InlineData(RetiredDoubt.TwinLeftoverWithoutFailsPairing)]
    public async Task Transfer_RetiredSecurityInDoubt_MovesNothing(RetiredDoubt doubt)
    {
        await SeedRetiredSecurity(doubt);
        var cusip = await SecurityCusip(_leftoverId, LeftoverTicker);
        var fund = await SeedHolding(_leftoverId, cusip, null);

        // The pass itself refuses, not only a later step under the locks.
        (await CreateService().Read(CancellationToken.None))
            .Candidates.Should()
            .BeEmpty();
        var result = await CreateService().Transfer(CancellationToken.None);

        result.Funds.Should().Be(0);
        result.Positions.Should().Be(0);
        (await SecurityCusip(_leftoverId, LeftoverTicker)).Should().Be(cusip);
        var kept = await Reload(fund);
        kept.EquityIssuerId.Should().Be(_leftoverId);
        kept.ListedTicker.Should().BeNull();
    }

    [Fact]
    public async Task Transfer_RetiredSecurityWithTheIssuerNumberOnlyInTheTrustsLei_Moves()
    {
        await SeedRetiredSecurity(RetiredDoubt.ReceiverLacksTheIssuerNumber);
        await SeedAnnualReport(ListerCik, "S000007701", LeftoverTicker, fundLei: TrustLei);
        await SeedPortfolioReport("1500001", holdings: (LeftoverCusip, TrustLei));
        await SeedPortfolioReport("1500002", holdings: (LeftoverCusip, TrustLei));
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await Reload(fund)).EquityIssuerId.Should().Be(_listerId);
    }

    // A live quotation abroad of the retired issuer's share is no market the issuer still trades on in the US.
    [Fact]
    public async Task Transfer_RetiredSecurityWithASecondLineAbroad_Moves()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        await using (var seed = FreshContext())
        {
            var security = await seed.Set<EquitySecurity>()
                .SingleAsync(row =>
                    row.EquityIssuerId == _leftoverId && row.Cusip == LeftoverCusip
                );
            seed.Add(
                new EquityListing
                {
                    EquitySecurityId = security.Id,
                    Ticker = "Q9X",
                    MarketIdentifierCode = "XETR",
                    MarketCountryCode = "DE",
                    IsDirectoryListed = true,
                    IsSecondLine = true,
                }
            );
            await seed.SaveChangesAsync();
        }
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await Reload(fund)).EquityIssuerId.Should().Be(_listerId);
    }

    [Fact]
    public async Task Transfer_RetiredSecuritysPositionAlreadyCarriesALabel_HoldsTheMoveBack()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);
        var labelled = await SeedHolding(
            _leftoverId,
            LeftoverCusip,
            ListerSiblingTicker,
            reportDate: Quarter.AddMonths(-3)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 1));
        (await SecurityCusip(_leftoverId, LeftoverTicker)).Should().Be(LeftoverCusip);
        (await Reload(fund)).EquityIssuerId.Should().Be(_leftoverId);
        (await Reload(labelled)).EquityIssuerId.Should().Be(_leftoverId);
    }

    [Fact]
    public async Task Transfer_ListerHoldsTheCusipUnderAnotherLabel_HoldsTheMoveBack()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);
        var unlabelled = await SeedHolding(
            _listerId,
            LeftoverCusip,
            null,
            reportDate: Quarter.AddMonths(-3)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 1));
        (await Reload(fund)).EquityIssuerId.Should().Be(_leftoverId);
        (await Reload(unlabelled)).ListedTicker.Should().BeNull();
    }

    [Fact]
    public async Task Transfer_DestinationKeyAlreadyTaken_HoldsTheMoveBack()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);
        // The same holder's same quarter already sits under the symbol through another CUSIP.
        var occupying = await SeedHolding(_listerId, ListerOtherCusip, LeftoverTicker, shares: 9);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 1));
        (await SecurityCusip(_leftoverId, LeftoverTicker)).Should().Be(LeftoverCusip);
        (await Reload(fund)).EquityIssuerId.Should().Be(_leftoverId);
        (await Reload(occupying)).Shares.Should().Be(9);
    }

    [Fact]
    public async Task Transfer_SecondPassAfterARetiredSecurityMoved_MovesNothing()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);
        await CreateService().Transfer(CancellationToken.None);

        var second = await CreateService().Transfer(CancellationToken.None);

        second.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        var moved = await Reload(fund);
        moved.EquityIssuerId.Should().Be(_listerId);
        moved.ListedTicker.Should().Be(LeftoverTicker);
        await using var read = FreshContext();
        (await read.Set<EquityListingCusipEvidence>().CountAsync(row => row.Cusip == LeftoverCusip))
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task Move_TwoPassesReadTheSameRetiredSecurity_OnlyTheFirstMovesIt()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);
        var first = CreateService();
        var second = CreateService();
        var firstSurvey = await first.Read(CancellationToken.None);
        var secondSurvey = await second.Read(CancellationToken.None);

        var moved = await first.Move(firstSurvey, CancellationToken.None);
        var late = await second.Move(secondSurvey, CancellationToken.None);

        moved.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        late.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await Reload(fund)).EquityIssuerId.Should().Be(_listerId);
        await using var read = FreshContext();
        (await read.Set<EquityListingCusipEvidence>().CountAsync(row => row.Cusip == LeftoverCusip))
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task Transfer_ConcurrentPassesOverOneRetiredSecurity_MoveItOnce()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);

        var results = await Task.WhenAll(
            CreateService().Transfer(CancellationToken.None),
            CreateService().Transfer(CancellationToken.None)
        );

        results.Sum(result => result.Funds).Should().Be(1);
        results.Sum(result => result.Positions).Should().Be(1);
        (await Reload(fund)).EquityIssuerId.Should().Be(_listerId);
    }

    [Fact]
    public async Task Transfer_RegisteredVetoContradictsTheShareClass_MovesNothing()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);
        var veto = Substitute.For<IListedCusipTransferVeto>();
        veto.Contradicted(
                Arg.Any<IReadOnlyCollection<ListedCusipPair>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => call.Arg<IReadOnlyCollection<ListedCusipPair>>());

        var result = await CreateService(veto).Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        await veto.Received(1)
            .Contradicted(
                Arg.Is<IReadOnlyCollection<ListedCusipPair>>(pairs =>
                    pairs.Single() == new ListedCusipPair(LeftoverCusip, LeftoverTicker)
                ),
                Arg.Any<CancellationToken>()
            );
        (await SecurityCusip(_leftoverId, LeftoverTicker)).Should().Be(LeftoverCusip);
        (await Reload(fund)).EquityIssuerId.Should().Be(_leftoverId);
    }

    [Fact]
    public async Task Transfer_RegisteredVetoCannotJudgeThePair_Moves()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);
        var veto = Substitute.For<IListedCusipTransferVeto>();
        veto.Contradicted(
                Arg.Any<IReadOnlyCollection<ListedCusipPair>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Array.Empty<ListedCusipPair>());

        var result = await CreateService(veto).Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await Reload(fund)).EquityIssuerId.Should().Be(_listerId);
    }

    [Fact]
    public async Task Transfer_RegisteredVetoFails_MovesNoRetiredSecurityThatPass()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);
        var veto = Substitute.For<IListedCusipTransferVeto>();
        veto.Contradicted(
                Arg.Any<IReadOnlyCollection<ListedCusipPair>>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new HttpRequestException("unreachable"));

        var result = await CreateService(veto).Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 0));
        (await Reload(fund)).EquityIssuerId.Should().Be(_leftoverId);
    }

    [Fact]
    public async Task Transfer_VetoRegistered_StillMovesAListedClaimWithoutAskingIt()
    {
        await Seed(Doubt.None);
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);
        var veto = Substitute.For<IListedCusipTransferVeto>();

        var result = await CreateService(veto).Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await Reload(fund)).EquityIssuerId.Should().Be(_trustId);
        await veto.DidNotReceiveWithAnyArgs().Contradicted(default, default);
    }

    [Fact]
    public async Task Transfer_AnotherIssuersDelistedListingOfTheSymbol_DoesNotHoldTheMoveBack()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        // A company that really traded the symbol years ago and gave it up: a recycled ticker.
        var former = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: LeftoverTicker,
            Name: "Former Company",
            Cik: "1777007",
            Cusip: "98765Z606",
            Active: false,
            DelistedOn: new DateOnly(2019, 3, 29)
        );
        await using (var seed = FreshContext())
        {
            seed.Set<EquityIssuer>().Add(former);
            seed.Set<EquityListingRetirementEvidence>()
                .Add(
                    new EquityListingRetirementEvidence
                    {
                        EquityIssuerId = former.Id,
                        ListedTicker = LeftoverTicker,
                        DelistedOn = new DateOnly(2019, 3, 29),
                    }
                );
            await seed.SaveChangesAsync();
        }
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await Reload(fund)).EquityIssuerId.Should().Be(_listerId);
        (await SecurityCusip(former.Id, LeftoverTicker)).Should().Be("98765Z606");
    }

    // With no recorded symbol start the date test always passes; the issuer-number proof is what
    // keeps a recycled symbol out, so the move proceeds on it.
    [Fact]
    public async Task Transfer_NoRecordedSymbolStart_Moves()
    {
        await SeedRetiredSecurity(RetiredDoubt.None, symbolStart: false);
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(1, 1, 1, 0));
        (await Reload(fund)).EquityIssuerId.Should().Be(_listerId);
    }

    [Fact]
    public async Task Transfer_ListerHoldsTheCusipUnderAnotherSymbolsLabel_HoldsTheMoveBack()
    {
        await SeedRetiredSecurity(RetiredDoubt.None);
        var fund = await SeedHolding(_leftoverId, LeftoverCusip, null);
        var labelled = await SeedHolding(
            _listerId,
            LeftoverCusip,
            ListerSiblingTicker,
            reportDate: Quarter.AddMonths(-3)
        );

        var result = await CreateService().Transfer(CancellationToken.None);

        result.Should().Be(new ListedCusipTransferService.Result(0, 0, 0, 1));
        (await Reload(fund)).EquityIssuerId.Should().Be(_leftoverId);
        (await Reload(labelled)).ListedTicker.Should().Be(ListerSiblingTicker);
    }

    // Each leftover's own CUSIP has one reporting registrant: the witness is read per candidate,
    // so two of them never pool into the two reporters neither has alone, and the pass admits
    // what the re-read under the locks would.
    [Fact]
    public async Task Read_TwoLeftoversSharingAnIssuerNumberWithOneReporterEach_AdmitsNeither()
    {
        await SeedRetiredSecurity(RetiredDoubt.ReceiverLacksTheIssuerNumber);
        await SeedAnotherLeftover(_listerId, "QFNE", "98765Z606", "S000007703");
        await SeedAnnualReport(ListerCik, "S000007701", LeftoverTicker, fundLei: TrustLei);
        await SeedPortfolioReport("1500001", holdings: (LeftoverCusip, TrustLei));
        await SeedPortfolioReport("1500002", holdings: ("98765Z606", TrustLei));

        var survey = await CreateService().Read(CancellationToken.None);

        survey.Candidates.Should().BeEmpty();
    }

    // The listed claim's number has one reporting registrant; a retired CUSIP of the same number
    // on another symbol, reported by a second one, must not lend it the witness.
    [Fact]
    public async Task Transfer_UnrelatedRetiredCusipSharingTheNumber_LeavesTheListedClaimsWitnessAsItWas()
    {
        await Seed(Doubt.ListerCarriesNoSuchIssuerNumber);
        await SeedAnnualReport(TrustCik, "S000006411", FundTicker, fundLei: TrustLei);
        await SeedPortfolioReport("1500001", holdings: (FundCusip, TrustLei));
        await SeedAnotherLeftover(_trustId, "QLFT", "81369Y803", "S000006499");
        await SeedPortfolioReport("1500002", holdings: ("81369Y803", TrustLei));
        var fund = await SeedHolding(_sponsorId, FundCusip, FundTicker);

        // Asserted on what the pass admits: the re-read under the locks sees one symbol, so a
        // pooled witness would be refused there and only the pass would show the leak.
        (await CreateService().Read(CancellationToken.None))
            .Candidates.Should()
            .NotContain(claim => claim.ListedTicker == FundTicker);
        await CreateService().Transfer(CancellationToken.None);

        (await ClaimOwner(_claimId)).Should().Be(_sponsorId);
        (await Reload(fund)).EquityIssuerId.Should().Be(_sponsorId);
    }

    // The retired issuer the directory made for the symbol, holding the fund's CUSIP on its own
    // security, and the trust that lists the symbol live on a fresh, unidentified security.
    private async Task SeedRetiredSecurity(RetiredDoubt doubt, bool symbolStart = true)
    {
        var cusip = doubt == RetiredDoubt.CusipFailsItsCheckDigit ? "98765Z102" : LeftoverCusip;
        var offMain = doubt == RetiredDoubt.CusipOffTheMainListing;
        var leftover = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: offMain ? "QLFX" : LeftoverTicker,
            Name: "Fund Leftover",
            Cik: "1777002",
            Cusip: offMain ? null : cusip,
            Isin: doubt == RetiredDoubt.SourceHasAnIsin ? "US98765Z1012" : null,
            Active: false,
            DelistedOn: doubt == RetiredDoubt.SourceDelisted ? new DateOnly(2025, 6, 30) : null
        );
        leftover.Presentation.Listing.WasReferenceListed =
            doubt == RetiredDoubt.SourceWasReferenceListed;
        if (offMain)
        {
            var away = UsEquityDirectory.GetOrAddListing(leftover, LeftoverTicker);
            away.Active = false;
            away.Security.Cusip = cusip;
        }
        if (doubt == RetiredDoubt.SourceIssuerStillLive)
            UsEquityDirectory.GetOrAddListing(leftover, "QOWN").Active = true;
        if (doubt == RetiredDoubt.SourceSecurityHasASecondUsListing)
            AddListing(leftover.Presentation.Listing.Security, "QFNX", active: false);
        if (doubt == RetiredDoubt.SourceDelistedTheSymbolOnAnotherListing)
            AddListing(
                AddSecurity(leftover),
                LeftoverTicker,
                active: false,
                venue: "XNYS"
            ).DelistedOn = new DateOnly(2019, 3, 29);

        var lister = Equibles.TestSupport.EquityIssuerSeed.Create(
            // Sorts first, so a guard that let two issuers through would pick the fund's.
            Id: new Guid("00000000-0000-0000-0000-000000000001"),
            Ticker: doubt == RetiredDoubt.DestinationIsItsIssuersPresentation
                ? LeftoverTicker
                : "QTRS",
            Name: "Fund Trust",
            Cik: ListerCik,
            ReferenceTickers: doubt == RetiredDoubt.DestinationIsNotAReferenceListing
                ? [ListerSiblingTicker]
                : [LeftoverTicker, ListerSiblingTicker]
        );
        var live = UsEquityDirectory.GetOrAddListing(lister, LeftoverTicker);
        if (doubt == RetiredDoubt.DestinationHasAnIsin)
            live.Security.Isin = "US98765Z9998";
        if (doubt == RetiredDoubt.DestinationHasACusip)
            live.Security.Cusip = "98765Z507";
        if (doubt == RetiredDoubt.DestinationListingInactive)
            live.Active = false;
        if (doubt == RetiredDoubt.TwoActiveListingsOnTheDestination)
            AddListing(
                AddSecurity(lister),
                LeftoverTicker,
                active: true,
                venue: "ARCX"
            ).IsReferenceListed = true;

        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "QOTR",
            Name: "Other Trust",
            Cik: "1777004",
            ReferenceTickers: doubt == RetiredDoubt.TwoLiveDestinationIssuers
                ? [LeftoverTicker]
                : []
        );
        if (doubt == RetiredDoubt.TwoLiveDestinationIssuers)
            UsEquityDirectory.GetOrAddListing(other, LeftoverTicker).MarketIdentifierCode = "ARCX";

        var holder = new InstitutionalHolder { Cik = "0001000001", Name = "Sample Capital" };
        _holderId = holder.Id;
        _leftoverId = leftover.Id;
        _listerId = lister.Id;

        await using (var seed = FreshContext())
        {
            seed.Set<EquityIssuer>().AddRange(leftover, lister, other);
            seed.Set<InstitutionalHolder>().Add(holder);
            seed.Set<AumQuarterlySnapshot>().Add(new AumQuarterlySnapshot { ReportDate = Quarter });
            seed.Set<FundSeries>()
                .Add(
                    Series(
                        doubt == RetiredDoubt.OnlySeriesBelongsToAnotherIssuer
                            ? other.Id
                            : lister.Id,
                        "S000007701",
                        LeftoverTicker
                    )
                );
            if (doubt == RetiredDoubt.TwoFundSeriesCarryTheSymbol)
                seed.Set<FundSeries>().Add(Series(lister.Id, "S000007702", LeftoverTicker));
            if (doubt != RetiredDoubt.NoFailsRecordPairsTheSymbol)
                seed.Set<FailToDeliverCusipSpan>()
                    .Add(
                        Span(
                            doubt == RetiredDoubt.FailsRecordForAnotherCusip ? "98765Z507" : cusip,
                            doubt == RetiredDoubt.FailsRecordForAnotherSymbol
                                ? "QOTH"
                                : LeftoverTicker
                        )
                    );
            if (
                doubt
                is RetiredDoubt.TwoRetiredSecuritiesCarryTheSymbol
                    or RetiredDoubt.TwinLeftoverWithAnIsin
                    or RetiredDoubt.TwinLeftoverWithoutFailsPairing
            )
            {
                // Another leftover of the same shape: whatever its own evidence, which of the two
                // is the fund's no stored fact says.
                seed.Set<EquityIssuer>()
                    .Add(
                        Equibles.TestSupport.EquityIssuerSeed.Create(
                            Ticker: LeftoverTicker,
                            Name: "Second Leftover",
                            Cik: "1777003",
                            Cusip: ListerOtherCusip,
                            Isin: doubt == RetiredDoubt.TwinLeftoverWithAnIsin
                                ? "US98765Z3099"
                                : null,
                            Active: false
                        )
                    );
                if (doubt != RetiredDoubt.TwinLeftoverWithoutFailsPairing)
                    seed.Set<FailToDeliverCusipSpan>().Add(Span(ListerOtherCusip, LeftoverTicker));
            }
            if (doubt == RetiredDoubt.CusipOnAnotherSecurity)
                seed.Set<EquityIssuer>()
                    .Add(
                        Equibles.TestSupport.EquityIssuerSeed.Create(
                            Ticker: "QHLD",
                            Name: "Holding Company",
                            Cik: "1777005",
                            Cusip: cusip
                        )
                    );
            if (doubt == RetiredDoubt.CusipAliased)
                seed.Set<EquityIssuerCusipAlias>()
                    .Add(new EquityIssuerCusipAlias { EquityIssuerId = other.Id, Cusip = cusip });
            if (doubt == RetiredDoubt.SourceRetirementRecordForTheSymbol)
                seed.Set<EquityListingRetirementEvidence>()
                    .Add(
                        new EquityListingRetirementEvidence
                        {
                            EquityIssuerId = leftover.Id,
                            ListedTicker = LeftoverTicker,
                            DelistedOn = new DateOnly(2019, 3, 29),
                        }
                    );
            await seed.SaveChangesAsync();
        }

        // A recorded start before the archive's first pairing bounds nothing; one after it does.
        // Two live listings of the symbol on the trust leave no one listing to date.
        if (symbolStart && doubt != RetiredDoubt.TwoActiveListingsOnTheDestination)
            await SeedSymbolStart(
                _listerId,
                LeftoverTicker,
                doubt == RetiredDoubt.FailsRecordBeforeTheSymbolStart
                    ? SpanFrom.AddDays(30)
                    : SpanFrom.AddDays(-30)
            );
        if (doubt != RetiredDoubt.ReceiverLacksTheIssuerNumber)
            await SeedClaim(_listerId, ListerSiblingTicker, ListerSiblingCusip);
        if (doubt == RetiredDoubt.CusipClaimedForAnotherSymbol)
            await SeedClaim(_listerId, "QOTH", cusip);
        if (doubt == RetiredDoubt.DestinationSymbolAlreadyClaimed)
            await SeedClaim(_listerId, LeftoverTicker, ListerOtherCusip);
        if (doubt == RetiredDoubt.CusipReportedWithAnotherIssuersLei)
        {
            await SeedAnnualReport(OtherCik, "S000001111", "OTHF", registrantLei: OtherLei);
            await SeedPortfolioReport("1500001", holdings: (cusip, OtherLei));
        }
        if (doubt == RetiredDoubt.SeriesEnded)
            await MarkLatestPortfolioReportFinal("S000007701");
    }

    private static FailToDeliverCusipSpan Span(string cusip, string symbol) =>
        new()
        {
            Cusip = cusip,
            Symbol = symbol,
            FirstSettledOn = SpanFrom,
            LastSettledOn = SpanThrough,
        };

    private static EquitySecurity AddSecurity(EquityIssuer issuer)
    {
        var security = new EquitySecurity { Issuer = issuer, EquityIssuerId = issuer.Id };
        issuer.Securities.Add(security);
        return security;
    }

    private static EquityListing AddListing(
        EquitySecurity security,
        string ticker,
        bool active,
        string venue = null
    )
    {
        var listing = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = ticker,
            MarketCountryCode = "US",
            MarketIdentifierCode = venue,
            Active = active,
        };
        security.Listings.Add(listing);
        return listing;
    }

    // The CUSIP the issuer's securities on the symbol still hold, or null once it moved.
    private async Task<string> SecurityCusip(Guid issuerId, string ticker)
    {
        await using var read = FreshContext();
        return await read.Set<EquityListing>()
            .Where(listing =>
                listing.Ticker == ticker
                && listing.Security.EquityIssuerId == issuerId
                && listing.Security.Cusip != null
            )
            .Select(listing => listing.Security.Cusip)
            .SingleOrDefaultAsync();
    }

    // One more leftover of the same shape on another symbol, with the trust's live reference
    // listing of that symbol, its fund series and the fails archive's pairing.
    private async Task<Guid> SeedAnotherLeftover(
        Guid toIssuerId,
        string ticker,
        string cusip,
        string seriesId
    )
    {
        var leftover = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: "Another Leftover",
            Cik: "1777006",
            Cusip: cusip,
            Active: false
        );
        var security = new EquitySecurity { EquityIssuerId = toIssuerId };
        var listing = AddListing(security, ticker, active: true);
        listing.IsReferenceListed = true;
        await using var seed = FreshContext();
        seed.Set<EquityIssuer>().Add(leftover);
        seed.Set<EquitySecurity>().Add(security);
        seed.Set<FundSeries>().Add(Series(toIssuerId, seriesId, ticker));
        seed.Set<FailToDeliverCusipSpan>().Add(Span(cusip, ticker));
        await seed.SaveChangesAsync();
        return leftover.Id;
    }
}
