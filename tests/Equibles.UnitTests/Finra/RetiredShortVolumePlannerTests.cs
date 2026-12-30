using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Finra.HostedService.Models;
using Equibles.Finra.HostedService.Services;
using SymbolClaim = Equibles.Finra.HostedService.Services.ListingSymbolStartRule.SymbolClaim;

namespace Equibles.UnitTests.Finra;

public class RetiredShortVolumePlannerTests
{
    private static readonly DateOnly Floor = new(2018, 8, 1);
    private static readonly DateOnly DelistedBefore = new(2026, 11, 1);
    private static readonly DateOnly Delisted = new(2021, 6, 30);

    private static RetiredShortVolumeListing Retired(
        string ticker,
        DateOnly? delistedOn,
        DateOnly? listedOn = null,
        Guid? issuerId = null
    ) =>
        new(
            Guid.NewGuid(),
            issuerId ?? Guid.NewGuid(),
            ticker,
            Active: false,
            listedOn,
            delistedOn
        );

    private static RetiredShortVolumeListing Active(string ticker, Guid? issuerId = null) =>
        new(Guid.NewGuid(), issuerId ?? Guid.NewGuid(), ticker, Active: true, null, null);

    private static ILookup<string, SymbolClaim> Claims(
        params (string Symbol, Guid IssuerId, DateOnly First, DateOnly Last)[] claims
    ) =>
        claims.ToLookup(
            claim => claim.Symbol,
            claim => new SymbolClaim(claim.IssuerId, claim.First, claim.Last),
            StringComparer.Ordinal
        );

    private static ListingSymbolStarts Starts(
        RetiredShortVolumeListing listing,
        DateOnly startsOn
    ) =>
        new([
            new EquityListingSymbolStart
            {
                EquityListingId = listing.Id,
                Ticker = listing.Ticker,
                StartsOn = startsOn,
                EvidenceSource = "test",
            },
        ]);

    private static ListingFormerSymbols Former(
        string ticker,
        params (Guid ListingId, DateOnly From, DateOnly Through)[] spans
    ) =>
        new(
            spans.Select(span => new EquityListingFormerSymbol
            {
                EquityListingId = span.ListingId,
                Ticker = ticker,
                HeldFrom = span.From,
                HeldThrough = span.Through,
                EvidenceSource = "test",
            })
        );

    private static RetiredShortVolumePlan Plan(
        IReadOnlyCollection<RetiredShortVolumeListing> listings,
        ILookup<string, SymbolClaim> claims = null,
        ListingSymbolStarts starts = null,
        ListingFormerSymbols former = null,
        IReadOnlyDictionary<string, EquityListingReference> activeHolders = null,
        IReadOnlyCollection<string> tickers = null,
        IEnumerable<(Guid ListingId, DateOnly Date)> stored = null
    ) =>
        RetiredShortVolumePlanner.Plan(
            new RetiredShortVolumePlanInputs
            {
                Listings = listings,
                ActiveHolders =
                    activeHolders
                    ?? listings
                        .Where(listing => listing.Active)
                        .DistinctBy(listing => listing.Ticker)
                        .ToDictionary(listing => listing.Ticker, listing => listing.Reference),
                Claims = claims ?? Claims(),
                SymbolStarts = starts ?? ListingSymbolStarts.None,
                FormerSymbols = former ?? ListingFormerSymbols.None,
                TickersToSync = tickers ?? [],
                StoredDates = (stored ?? []).ToLookup(row => row.ListingId, row => row.Date),
                Floor = Floor,
                DelistedBefore = DelistedBefore,
            }
        );

    private static void ShouldRefuse(
        RetiredShortVolumePlan plan,
        RetiredShortVolumeRefusalReason reason,
        params RetiredShortVolumeListing[] listings
    ) =>
        plan
            .Refused.Should()
            .BeEquivalentTo(
                listings.Select(listing => new RetiredShortVolumeRefusal(
                    listing.Reference,
                    listing.DelistedOn.Value,
                    reason
                ))
            );

    [Fact]
    public void Plan_DatedRetiredListing_IsAdmittedFromTheFloorThroughItsDelisting()
    {
        var retired = Retired("GONE", Delisted);

        var plan = Plan([retired]);

        plan.Admitted.Should()
            .Equal(new RetiredShortVolumeAdmission(retired.Reference, Floor, Delisted));
        plan.Refused.Should().BeEmpty();
        plan.AdmittedOn(Floor.AddDays(-1)).Should().BeEmpty();
        plan.AdmittedOn(Floor).Should().ContainKey("GONE");
        plan.AdmittedOn(Delisted)["GONE"].Should().Be(retired.Reference);
        plan.AdmittedOn(Delisted.AddDays(1)).Should().BeEmpty();
    }

    [Fact]
    public void Plan_ActiveUndatedAndOutOfRangeListings_AreNoCandidates()
    {
        var plan = Plan([
            Active("LIVE"),
            Retired("NODATE", null),
            Retired("LATE", DelistedBefore),
            Retired("EARLY", Floor.AddDays(-1)),
            Retired("LAST", DelistedBefore.AddDays(-1)),
        ]);

        plan.Admitted.Select(entry => entry.Listing.ListedTicker).Should().Equal("LAST");
        plan.Refused.Should().BeEmpty();
    }

    [Fact]
    public void Plan_UndatedInactiveSibling_RefusesEveryRetiredListingOfTheSymbol()
    {
        // ROCC: one retired listing carries its delisting date and another none, so the undated one
        // may have held the symbol on any of the dates.
        var first = Retired("ROCC", new DateOnly(2020, 3, 2));
        var second = Retired("ROCC", Delisted);

        var plan = Plan([first, second, Retired("ROCC", null)]);

        plan.Admitted.Should().BeEmpty();
        ShouldRefuse(plan, RetiredShortVolumeRefusalReason.UndatedInactiveSibling, first, second);
    }

    [Fact]
    public void Plan_TiedDelistingDates_RefusesTheTiedListingsOnly()
    {
        var earlier = Retired("TIED", new DateOnly(2019, 5, 1));
        var one = Retired("TIED", Delisted);
        var two = Retired("TIED", Delisted);
        var later = Retired("TIED", new DateOnly(2023, 1, 5));

        var plan = Plan([one, later, two, earlier]);

        ShouldRefuse(plan, RetiredShortVolumeRefusalReason.TiedDelistingDate, one, two);
        plan.Admitted.Should()
            .Equal([
                new RetiredShortVolumeAdmission(earlier.Reference, Floor, earlier.DelistedOn.Value),
                new RetiredShortVolumeAdmission(
                    later.Reference,
                    Delisted.AddDays(1),
                    later.DelistedOn.Value
                ),
            ]);
    }

    [Fact]
    public void Plan_EarlierRetiredSibling_KeepsItsOwnDates()
    {
        var earlier = Retired("SEQ", new DateOnly(2019, 5, 1));
        var later = Retired("SEQ", Delisted, listedOn: new DateOnly(2019, 1, 2));

        var plan = Plan([later, earlier]);

        plan.AdmittedOn(new DateOnly(2019, 5, 1))["SEQ"].Should().Be(earlier.Reference);
        plan.AdmittedOn(new DateOnly(2019, 5, 2))["SEQ"].Should().Be(later.Reference);
    }

    [Fact]
    public void Plan_ListingDate_BoundsTheWindow()
    {
        var retired = Retired("NEWCO", Delisted, listedOn: new DateOnly(2020, 2, 3));

        Plan([retired]).Admitted.Single().From.Should().Be(new DateOnly(2020, 2, 3));
    }

    [Fact]
    public void Plan_RecordedSymbolStart_BoundsTheWindow()
    {
        var retired = Retired("NEWCO", Delisted, listedOn: new DateOnly(2019, 2, 4));

        Plan([retired], starts: Starts(retired, new DateOnly(2020, 7, 1)))
            .Admitted.Single()
            .From.Should()
            .Be(new DateOnly(2020, 7, 1));
    }

    [Fact]
    public void Plan_StartAfterTheDelisting_IsRefusedAsEmpty()
    {
        var retired = Retired("BADDT", Delisted, listedOn: Delisted.AddDays(1));

        ShouldRefuse(Plan([retired]), RetiredShortVolumeRefusalReason.EmptyAdmittedWindow, retired);
    }

    // An earlier holder that last filed on 15 January 2020 and traded on through March.
    private static readonly DateOnly EarlierLastFiled = new(2020, 1, 15);

    private static ILookup<string, SymbolClaim> EarlierClaim(
        RetiredShortVolumeListing listing,
        DateOnly? ownFirst = null
    )
    {
        var earlier = (listing.Ticker, Guid.NewGuid(), new DateOnly(2019, 2, 1), EarlierLastFiled);
        return ownFirst is { } first
            ? Claims(earlier, (listing.Ticker, listing.EquityIssuerId, first, new(2021, 5, 3)))
            : Claims(earlier);
    }

    private static IEnumerable<(Guid, DateOnly)> Days(
        RetiredShortVolumeListing listing,
        DateOnly from,
        DateOnly through
    ) =>
        Enumerable
            .Range(0, through.DayNumber - from.DayNumber + 1)
            .Select(offset => (listing.Id, from.AddDays(offset)));

    [Fact]
    public void Plan_StoredRowsBreakBetweenHolders_StartsAtTheListingsOwnRun()
    {
        // The earlier holder traded two months past its last filing plus the slack.
        var retired = Retired("REUSE", Delisted);

        var plan = Plan(
            [retired],
            EarlierClaim(retired),
            stored: Days(retired, new(2020, 1, 2), new(2020, 3, 20))
                .Concat(Days(retired, new(2020, 6, 1), new(2020, 7, 1)))
        );

        plan.Admitted.Should()
            .Equal([new RetiredShortVolumeAdmission(retired.Reference, new(2020, 6, 1), Delisted)]);
    }

    [Fact]
    public void Plan_HalfFinishedBackfill_KeepsTheDatesItHasNotReached()
    {
        // The newest dates are filed first. Behind an earlier holder's rows they look like the
        // listing's whole run, which must not move its start up to them.
        var retired = Retired("REUSE", Delisted);
        var ownFirst = new DateOnly(2020, 6, 10);
        var earlierRows = Days(retired, new(2020, 1, 2), new(2020, 3, 20)).ToList();
        var filed = Days(retired, new(2021, 3, 1), Delisted);

        foreach (var stored in new[] { earlierRows, [.. earlierRows, .. filed] })
            Plan([retired], EarlierClaim(retired, ownFirst), stored: stored)
                .Admitted.Single()
                .From.Should()
                .Be(ownFirst);
    }

    [Fact]
    public void Plan_EarlierHoldersRowsPastTheListingDate_StartAfterThem()
    {
        var retired = Retired("REUSE", Delisted, listedOn: new DateOnly(2020, 2, 3));

        Plan(
            [retired],
            EarlierClaim(retired),
            stored: Days(retired, new(2020, 1, 2), new(2020, 3, 20))
                .Concat(Days(retired, new(2020, 6, 1), Delisted))
        )
            .Admitted.Single()
            .From.Should()
            .Be(new DateOnly(2020, 3, 21));
    }

    [Theory]
    // The own issuer's first statement, and never before the slack after the earlier one's last.
    [InlineData("2020-06-10", "2020-06-10")]
    [InlineData("2020-01-20", "2020-02-15")]
    public void Plan_NothingStoredNorListed_StartsAtTheOwnIssuersFirstStatement(
        string ownFirst,
        string from
    )
    {
        var retired = Retired("REUSE", Delisted);

        Plan([retired], EarlierClaim(retired, DateOnly.Parse(ownFirst)))
            .Admitted.Single()
            .From.Should()
            .Be(DateOnly.Parse(from));
    }

    [Fact]
    public void Plan_NothingShowsWhenTheListingTookOver_IsRefused()
    {
        var retired = Retired("REUSE", Delisted);

        ShouldRefuse(
            Plan([retired], EarlierClaim(retired)),
            RetiredShortVolumeRefusalReason.ConflictingIssuerEvidence,
            retired
        );
    }

    [Fact]
    public void Plan_EarlierClaimEndingBeforeTheFirstImportedDate_StillNeedsAStart()
    {
        // The earlier holder may trade on past the first file, which says nothing about who did.
        var retired = Retired("REUSE", Delisted);
        var earlier = ("REUSE", Guid.NewGuid(), new DateOnly(2016, 2, 1), Floor.AddDays(-40));
        var ownFirst = new DateOnly(2019, 7, 1);

        ShouldRefuse(
            Plan([retired], Claims(earlier)),
            RetiredShortVolumeRefusalReason.ConflictingIssuerEvidence,
            retired
        );
        Plan(
            [retired],
            Claims(earlier, ("REUSE", retired.EquityIssuerId, ownFirst, new DateOnly(2021, 5, 3)))
        )
            .Admitted.Single()
            .From.Should()
            .Be(ownFirst);
    }

    [Fact]
    public void Plan_RecordedStartOrLaterSibling_SettlesTheEarlierClaim()
    {
        var retired = Retired("REUSE", Delisted);
        var startsOn = EarlierLastFiled.AddDays(4);
        var sibling = Retired("REUSE", new DateOnly(2020, 4, 30));

        Plan([retired], EarlierClaim(retired), Starts(retired, startsOn))
            .Admitted.Single()
            .From.Should()
            .Be(startsOn);
        Plan([retired, sibling], EarlierClaim(retired))
            .Admitted.Single(entry => entry.Listing == retired.Reference)
            .From.Should()
            .Be(new DateOnly(2020, 5, 1));
    }

    [Fact]
    public void Plan_ListedAfterTheEarlierIssuersClaim_StartsOnItsListingDate()
    {
        var lastFiled = new DateOnly(2019, 11, 8);
        var retired = Retired("REUSE", Delisted, listedOn: lastFiled.AddDays(4));

        Plan([retired], Claims(("REUSE", Guid.NewGuid(), new DateOnly(2017, 2, 1), lastFiled)))
            .Admitted.Single()
            .From.Should()
            .Be(lastFiled.AddDays(4));
    }

    [Theory]
    // Still stated after the delisting, on the day of it, and first stated just after it.
    [InlineData("2019-02-01", "2024-02-01")]
    [InlineData("2019-02-01", "2021-06-30")]
    [InlineData("2021-07-30", "2024-02-01")]
    // Ended so close to the delisting that no date is clear of it.
    [InlineData("2019-02-01", "2021-05-31")]
    public void Plan_AnotherIssuersClaimThroughTheDelisting_IsRefused(string first, string last)
    {
        var retired = Retired("CLASH", Delisted);

        var plan = Plan(
            [retired],
            Claims(("CLASH", Guid.NewGuid(), DateOnly.Parse(first), DateOnly.Parse(last)))
        );

        plan.Admitted.Should().BeEmpty();
        ShouldRefuse(plan, RetiredShortVolumeRefusalReason.ConflictingIssuerEvidence, retired);
    }

    [Fact]
    public void Plan_ClaimOverlappingTheOwnIssuers_IsRefused()
    {
        var retired = Retired("CLASH", Delisted);

        var plan = Plan(
            [retired],
            Claims(
                (
                    "CLASH",
                    retired.EquityIssuerId,
                    new DateOnly(2019, 3, 1),
                    new DateOnly(2021, 5, 3)
                ),
                ("CLASH", Guid.NewGuid(), new DateOnly(2018, 3, 1), new DateOnly(2019, 9, 2))
            )
        );

        ShouldRefuse(plan, RetiredShortVolumeRefusalReason.ConflictingIssuerEvidence, retired);
    }

    [Fact]
    public void Plan_ClaimFirstStatedPastTheSlackAfterTheDelisting_ChangesNothing()
    {
        var retired = Retired("CLEAR", Delisted);

        Plan(
            [retired],
            Claims(("CLEAR", Guid.NewGuid(), new DateOnly(2021, 7, 31), new DateOnly(2026, 2, 1)))
        )
            .Admitted.Should()
            .Equal(new RetiredShortVolumeAdmission(retired.Reference, Floor, Delisted));
    }

    [Fact]
    public void Plan_ClaimOfAnIssuerSpellingAnotherLine_IsNotTheCandidatesClaim()
    {
        // Both spellings read ABCPA on a cover page; the other issuer's own line says which it meant.
        var retired = Retired("ABCPA", Delisted);
        var other = Guid.NewGuid();
        var claims = Claims(("ABCPA", other, new DateOnly(2019, 2, 1), new DateOnly(2024, 2, 1)));

        Plan([retired, Active("ABC-PA", other)], claims).Admitted.Should().ContainSingle();
        // An issuer that also had a line spelled like the candidate may have meant that one.
        ShouldRefuse(
            Plan(
                [
                    retired,
                    Active("ABC-PA", other),
                    Retired("ABCPA", DelistedBefore, issuerId: other),
                ],
                claims
            ),
            RetiredShortVolumeRefusalReason.ConflictingIssuerEvidence,
            retired
        );
        ShouldRefuse(
            Plan([retired], claims),
            RetiredShortVolumeRefusalReason.ConflictingIssuerEvidence,
            retired
        );
    }

    [Fact]
    public void Plan_OtherSpellingFromAnotherTime_DoesNotExplainAClaimAway()
    {
        var retired = Retired("ABCPA", Delisted);
        var other = Guid.NewGuid();
        var claims = Claims(("ABCPA", other, new DateOnly(2021, 2, 1), new DateOnly(2021, 8, 2)));
        var preferred = Active("ABC-PA", other);

        foreach (
            var elsewhen in new[]
            {
                preferred with
                {
                    ListedOn = new DateOnly(2024, 3, 1),
                },
                Retired("ABC-PA", new DateOnly(2019, 3, 1), issuerId: other),
            }
        )
            ShouldRefuse(
                Plan([retired, elsewhen], claims),
                RetiredShortVolumeRefusalReason.ConflictingIssuerEvidence,
                retired
            );
        Plan([retired, preferred with { ListedOn = new DateOnly(2021, 1, 20) }], claims)
            .Admitted.Should()
            .ContainSingle();
    }

    [Fact]
    public void Plan_CaseVariantSymbols_AreDifferentSecurities()
    {
        var preferred = Retired("TpC", Delisted);
        var common = Active("TPC");
        var claims = Claims(
            ("TPC", common.EquityIssuerId, new DateOnly(2019, 2, 1), new DateOnly(2026, 2, 1))
        );

        var plan = Plan([preferred, common, Retired("tPC", null)], claims);

        var admitted = plan.AdmittedOn(Delisted);
        admitted.Should().ContainSingle().Which.Key.Should().Be("TpC");
        admitted.ContainsKey("TPC").Should().BeFalse();
    }

    [Fact]
    public void AdmittedOn_ActiveHolderWithAStart_TakesOverFromThatDate()
    {
        var retired = Retired("TAKEN", Delisted);
        var holder = Active("TAKEN");
        var startsOn = new DateOnly(2021, 3, 1);

        var plan = Plan([retired, holder], starts: Starts(holder, startsOn));

        plan.AdmittedOn(startsOn.AddDays(-1))["TAKEN"].Should().Be(retired.Reference);
        plan.AdmittedOn(startsOn).Should().BeEmpty();
    }

    [Fact]
    public void Plan_ActiveHolderWithoutAStart_KeepsTheWholeSymbol()
    {
        var retired = Retired("TAKEN", Delisted);

        ShouldRefuse(
            Plan([retired, Active("TAKEN")]),
            RetiredShortVolumeRefusalReason.SymbolHeldByAnotherListing,
            retired
        );
        // The current map leaves out a symbol two active listings share, yet either may hold it.
        ShouldRefuse(
            Plan(
                [retired, Active("TAKEN"), Active("TAKEN")],
                activeHolders: new Dictionary<string, EquityListingReference>()
            ),
            RetiredShortVolumeRefusalReason.SymbolHeldByAnotherListing,
            retired
        );
    }

    [Fact]
    public void AdmittedOn_RecordedFormerSymbol_KeepsItsSpan()
    {
        var retired = Retired("OLDV", Delisted);
        var from = new DateOnly(2019, 4, 1);
        var through = new DateOnly(2020, 4, 1);

        // Two listings claiming the same span name neither, and still leave it to neither.
        foreach (var claimants in new[] { 1, 2 })
        {
            var plan = Plan(
                [retired],
                former: Former(
                    "OLDV",
                    Enumerable
                        .Range(0, claimants)
                        .Select(_ => (Guid.NewGuid(), from, through))
                        .ToArray()
                )
            );

            plan.AdmittedOn(from.AddDays(-1)).Should().ContainKey("OLDV");
            plan.AdmittedOn(from).Should().BeEmpty();
            plan.AdmittedOn(through).Should().BeEmpty();
            plan.AdmittedOn(through.AddDays(1)).Should().ContainKey("OLDV");
        }
    }

    [Fact]
    public void Plan_ListingRenamedBeforeItRetired_IsNamedByItsLastSymbolOnlyAfterTheOthers()
    {
        var retired = Retired("NEW", Delisted);
        var heldThrough = new DateOnly(2021, 3, 31);

        var plan = Plan(
            [retired],
            former: Former("OLD", (retired.Id, new DateOnly(2020, 1, 2), heldThrough))
        );

        // Neither while it was OLD nor before: a former symbol always precedes the current one.
        plan.AdmittedOn(new DateOnly(2019, 6, 3)).Should().BeEmpty();
        plan.AdmittedOn(new DateOnly(2020, 6, 1)).Should().BeEmpty();
        plan.AdmittedOn(heldThrough).Should().BeEmpty();
        plan.AdmittedOn(heldThrough.AddDays(1))["NEW"].Should().Be(retired.Reference);
    }

    [Fact]
    public void Plan_ListingUnderAnotherSymbolThroughItsDelisting_IsRefused()
    {
        var retired = Retired("NEW", Delisted);

        ShouldRefuse(
            Plan(
                [retired],
                former: new([
                    Span(retired, "OLDER", new DateOnly(2018, 1, 2), new DateOnly(2019, 12, 31)),
                    Span(retired, "OLD", new DateOnly(2020, 1, 2), Delisted),
                ])
            ),
            RetiredShortVolumeRefusalReason.EmptyAdmittedWindow,
            retired
        );
    }

    [Fact]
    public void Plan_FormerSymbolThatOnlyDropsTheSeparator_IsNoOtherSymbol()
    {
        var retired = Retired("BRX-B", Delisted);

        Plan([retired], former: Former("BRXB", (retired.Id, Floor, Delisted)))
            .Admitted.Should()
            .ContainSingle();
    }

    private static EquityListingFormerSymbol Span(
        RetiredShortVolumeListing listing,
        string ticker,
        DateOnly from,
        DateOnly through
    ) =>
        new()
        {
            EquityListingId = listing.Id,
            Ticker = ticker,
            HeldFrom = from,
            HeldThrough = through,
            EvidenceSource = "test",
        };

    [Fact]
    public void Outdated_AnyChangeToTheListingsOfASymbol_NamesItsAdmittedListing()
    {
        var kept = Retired("KEPT", Delisted);
        var changed = Retired("MOVE", Delisted);
        var plan = Plan([kept, changed]);
        var admitted = plan.AdmittedOn(Delisted);

        plan.Outdated(admitted, [changed, kept]).Should().BeEmpty();
        foreach (
            var current in new RetiredShortVolumeListing[][]
            {
                [changed with { Active = true, DelistedOn = null }],
                [changed with { DelistedOn = Delisted.AddDays(-1) }],
                [changed, Active("MOVE")],
                [changed, Retired("MOVE", null)],
                [],
            }
        )
            plan.Outdated(admitted, [kept, .. current]).Should().Equal(changed.Id);
    }

    [Fact]
    public void AdmittedOn_TwoRetiredListingsOfOneSymbol_NamesNeither()
    {
        var first = Retired("TWICE", Delisted).Reference;
        var second = Retired("TWICE", Delisted).Reference;
        var plan = new RetiredShortVolumePlan(
            [new(first, Floor, Delisted), new(second, Delisted, Delisted)],
            [],
            Array.Empty<RetiredShortVolumeListing>().ToLookup(listing => listing.Ticker),
            Array.Empty<EquityListingReference>().ToLookup(listing => listing.ListedTicker),
            ListingSymbolStarts.None,
            ListingFormerSymbols.None
        );

        plan.AdmittedOn(Delisted.AddDays(-1))["TWICE"].Should().Be(first);
        plan.AdmittedOn(Delisted).Should().BeEmpty();
    }

    [Fact]
    public void Plan_TickerFilter_LimitsTheCandidatesButNotTheirCollisions()
    {
        var wanted = Retired("WANT", Delisted);
        var held = Retired("HELD", Delisted);

        var plan = Plan(
            [wanted, held, Retired("OTHER", Delisted), Active("HELD")],
            tickers: ["WANT", "HELD", "other"]
        );

        plan.Admitted.Select(entry => entry.Listing).Should().Equal(wanted.Reference);
        ShouldRefuse(plan, RetiredShortVolumeRefusalReason.SymbolHeldByAnotherListing, held);
    }

    [Fact]
    public void Plan_TickerFilter_KeepsLetterCaseAndIgnoresBlanks()
    {
        var preferred = Retired("TpC", Delisted);
        var common = Retired("TPC", Delisted);

        Plan([preferred, common], tickers: [" TpC ", ""])
            .Admitted.Select(entry => entry.Listing)
            .Should()
            .Equal(preferred.Reference);
        Plan([preferred, common], tickers: ["TPC"])
            .Admitted.Select(entry => entry.Listing)
            .Should()
            .Equal(common.Reference);
    }
}
