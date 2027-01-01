using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

/// <summary>
/// One issuer whose main number follows an old one on the same symbol, stated on its own cover page
/// long before the change. Each test changes the one thing that decides.
/// </summary>
public class UnrecordedVerdictRuleTests
{
    private const string Main = "000009100";
    private const string Old = "000001100";
    private const string Older = "000005100";
    private const string OwnCik = "1";
    private const string OtherCik = "2";
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private static readonly DateOnly First = new(2018, 1, 2);
    private static readonly DateOnly Last = new(2024, 10, 1);
    private static readonly DateOnly NextDay = Last.AddDays(1);

    // A cancelled share's bar: half the holders stay, five at the same count.
    private static readonly HolderContinuityFigures Continue = new(20, 20, 15, 5, 0, null);
    private static readonly HolderContinuityFigures TooFew = new(4, 4, 1, 0, 0, null);

    private readonly List<CusipSpan> _spans =
    [
        new(Main, "CO", NextDay, new(2026, 11, 30)),
        new(Old, "CO", First, Last),
    ];
    private readonly List<(string Symbol, Guid IssuerId, DateOnly FiledOn)> _statements =
    [
        ("CO", Issuer, new(2024, 3, 1)),
    ];
    private readonly List<(Guid IssuerId, string Cusip)> _records = [(Issuer, Main)];
    private readonly List<(string Cusip, OwnershipFiling Filing)> _filings = [];
    private readonly HashSet<string> _searched = [Old, Older];
    private readonly Dictionary<string, RegistrantFilingList> _lists = new()
    {
        [OwnCik] = List(OwnCik, eightKs: [new(2024, 5, 1)]),
    };
    private readonly List<(Guid IssuerId, string Cusip, UnrecordedHolders Holders)> _cases =
    [
        (Issuer, Old, new(Continue)),
    ];
    private readonly HashSet<(Guid, string)> _withdrawn = [];
    private readonly HashSet<string> _ownCiks = [OwnCik];
    private bool _isFollowed = true;
    private string _symbol = "CO";
    private readonly List<(Guid IssuerId, string Cusip)> _leaving = [];

    [Fact]
    public void Judge_CoverPageStatesTheSymbolAndHoldersContinue_IsProven()
    {
        var verdict = Judge();

        verdict.Outcome.Should().Be(CusipHandoverOutcome.Proven);
        verdict.Reason.Should().Be(CusipHandoverReason.CoverPages);
        verdict.Path.Should().Be("same symbol");
        (verdict.NextCusip, verdict.NextStartsOn).Should().Be((Main, NextDay));
        verdict.WaitsFor.Should().Be(CusipHolderCondition.None);
    }

    [Fact]
    public void Judge_PairWasWithdrawn_IsRefusedWhateverElseHolds()
    {
        _withdrawn.Add((Issuer, Old));

        Should(CusipHandoverOutcome.Refused, CusipHandoverReason.AnotherSecurity);
    }

    [Fact]
    public void Judge_NextNumberIsLeavingTheIssuer_IsUndecided()
    {
        _leaving.Add((Issuer, Main));

        Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.SuccessorMoved);
    }

    // Witnesses

    [Fact]
    public void Judge_SearchNotReadWhole_IsNotJudgedOnPartOfTheHits()
    {
        _searched.Clear();
        Names(OwnCik, "71", new(2023, 1, 1));

        var verdict = Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.SubjectUnread);
        verdict.Unread.Should().Be(CusipUnreadEvidence.Search);
        verdict.OwnWitnesses.Should().Be(0);
    }

    [Theory]
    // Filers that share a CIK are one witness.
    [InlineData("71", "71 72", false)]
    [InlineData("71", "72", true)]
    public void Judge_TwoFilingsNameTheIssuer_ProveOnlyFromIndependentFilers(
        string one,
        string other,
        bool proven
    )
    {
        _statements.Clear();
        Names(OwnCik, one, new(2023, 1, 1));
        Names(OwnCik, other, new(2023, 2, 1));

        var verdict = Judge();

        verdict.OwnWitnesses.Should().Be(proven ? 2 : 1);
        verdict
            .Reason.Should()
            .Be(proven ? CusipHandoverReason.OwnershipFilings : CusipHandoverReason.NoProof);
    }

    [Fact]
    public void Judge_CompanyFilesAboutItself_IsNoWitness()
    {
        Names(OwnCik, OwnCik, new(2023, 1, 1));

        Judge().OwnWitnesses.Should().Be(0);
    }

    [Theory]
    [InlineData(120, 2)]
    [InlineData(121, 1)]
    public void Judge_FilingLongAfterTheLastDay_IsNoEvidence(int daysAfter, int witnesses)
    {
        Names(OwnCik, "71", new(2023, 1, 1));
        Names(OwnCik, "72", Last.AddDays(daysAfter));

        Judge().OwnWitnesses.Should().Be(witnesses);
    }

    [Fact]
    public void Judge_AllWitnessesFiledAfterTheChange_ProveNothing()
    {
        _statements.Clear();
        Names(OwnCik, "71", Last.AddDays(10));
        Names(OwnCik, "72", Last.AddDays(20));

        Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.NoProof);
    }

    [Fact]
    public void Judge_FilerNamedTheOldRegistrantThenTheNew_WitnessesTheOld()
    {
        Names(OtherCik, "71", new(2023, 1, 1));
        Names(OwnCik, "71", Last.AddDays(5));

        var verdict = Judge();

        (verdict.OwnWitnesses, verdict.OtherWitnesses).Should().Be((0, 1));
    }

    [Fact]
    public void Judge_LastYearsNameTheIssuerAndTheWholeLifeNobody_TakesTheLastYears()
    {
        _statements.Clear();
        foreach (var filer in new[] { "71", "72", "73" })
            Names(OtherCik, filer, new(2018, 6, 1));
        foreach (var filer in new[] { "81", "82", "83", "84" })
            Names(OwnCik, filer, new(2024, 1, 1));

        var verdict = Judge();

        verdict.SubjectCik.Should().Be(OwnCik);
        verdict.Reason.Should().Be(CusipHandoverReason.OwnershipFilings);
    }

    [Theory]
    [InlineData(true, 3, CusipHandoverOutcome.Proven, CusipHandoverReason.OwnershipFilings)]
    [InlineData(false, 3, CusipHandoverOutcome.Proven, CusipHandoverReason.OwnershipFilings)]
    [InlineData(false, 2, CusipHandoverOutcome.Undecided, CusipHandoverReason.SubjectUnverified)]
    [InlineData(true, 2, CusipHandoverOutcome.Proven, CusipHandoverReason.OwnershipFilings)]
    public void Judge_OnlySearchHitsNameTheIssuer_NeedsTheHolders(
        bool isStored,
        int sameCount,
        CusipHandoverOutcome outcome,
        CusipHandoverReason reason
    )
    {
        _statements.Clear();
        Names(OwnCik, "71", new(2023, 1, 1), isStored);
        Names(OwnCik, "72", new(2023, 2, 1), isStored: false);
        Holders(new(Continue with { SameCount = sameCount }));

        Should(outcome, reason).RestsOnSearchOnly.Should().Be(!isStored);
    }

    // A filing that was read and names the successor says nothing about whose number it was before.
    [Theory]
    // One of the two filers names it later, and is a witness for the old registrant still.
    [InlineData(OtherCik, "72")]
    // The successor is the issuer as well, and a filer of its own names it.
    [InlineData("4", "74")]
    public void Judge_OnlyTheSuccessorsFilingWasRead_RestsOnTheSearch(
        string successor,
        string filer
    )
    {
        const string ownToo = "4";
        _ownCiks.Add(ownToo);
        _lists[ownToo] = List(ownToo, eightKs: [new(2024, 5, 1)]);
        _statements.Clear();
        foreach (var searched in new[] { "71", "72", "73" })
            Names(OwnCik, searched, new(2023, 1, 1), isStored: false);
        Names(successor, filer, Last.AddDays(10));
        Holders(new(Continue with { SameCount = 2 }));

        var verdict = Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.SubjectUnverified);
        verdict.SubjectCik.Should().Be(OwnCik);
        verdict.RestsOnSearchOnly.Should().BeTrue();
    }

    [Fact]
    public void Judge_MoreWitnessesNameAnotherCompany_IsRefused()
    {
        Names(OtherCik, "71", new(2023, 1, 1));
        Names(OtherCik, "72", new(2023, 1, 1));

        Should(CusipHandoverOutcome.Refused, CusipHandoverReason.OwnershipFilersNameOther);
    }

    // Holders

    [Fact]
    public void Judge_HoldersUnread_WaitsAndSaysWhatItBecomes()
    {
        Holders(null);

        var verdict = Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.ContinuityUnread);
        verdict.Proof.Should().Be(CusipHandoverProof.CoverPages);
        verdict.WaitsFor.Should().Be(CusipHolderCondition.None);
        verdict.ReasonIfShown.Should().Be(CusipHandoverReason.CoverPages);
        verdict.ReasonIfNotShown.Should().BeNull();
        verdict.Unread.Should().Be(CusipUnreadEvidence.Holders);
    }

    [Theory]
    [InlineData(true, CusipHandoverReason.ContinuityUnread)]
    [InlineData(false, CusipHandoverReason.CoverPages)]
    public void Judge_ProofByDatesAlone_WaitsOnlyWhenANumberFollows(
        bool isFollowed,
        CusipHandoverReason reason
    )
    {
        // The company was renamed, and its new symbol has no fails near the change.
        _spans[1] = new(Old, "OTH", First, Last);
        _spans[0] = new(Main, "CO", Last.AddDays(90), new(2026, 11, 30));
        _statements.Clear();
        _statements.Add(("OTH", Issuer, new(2024, 3, 1)));
        _statements.Add(("CO", Issuer, Last.AddDays(10)));
        _symbol = "OTH";
        _isFollowed = isFollowed;
        Holders(null);

        var verdict = Judge();

        (verdict.Path, verdict.NextCusip).Should().Be(("cover dates", null));
        verdict.Reason.Should().Be(reason);
    }

    [Fact]
    public void Judge_AnotherCompanyStatesTheSymbol_IsRefusedWithItsWitnesses()
    {
        _statements.Add(("CO", Other, new(2020, 3, 1)));
        _statements.Add(("CO", Other, new(2021, 3, 1)));
        Names(OtherCik, "71", new(2023, 1, 1));

        Should(CusipHandoverOutcome.Refused, CusipHandoverReason.OtherRegistrant)
            .OtherWitnesses.Should()
            .Be(1);
    }

    [Fact]
    public void Judge_HoldersContradictTheProof_IsUndecided()
    {
        Holders(new(new(400, 400, 100, 1, 0, null)));

        Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.HoldersDoNotContinue);
    }

    [Theory]
    [InlineData(false, true, CusipHandoverReason.LateUse)]
    [InlineData(true, false, CusipHandoverReason.HeldTogether)]
    [InlineData(true, true, CusipHandoverReason.HeldTogether)]
    public void Judge_OldNumberStaysInUse_IsUndecided(
        bool together,
        bool late,
        CusipHandoverReason reason
    )
    {
        Holders(new(Continue, together, late));

        Should(CusipHandoverOutcome.Undecided, reason);
    }

    // A class of shares folded into a receipt that already traded: the holders pass every bar, and only
    // the receipt's earlier filers tell.
    [Theory]
    [InlineData(42, CusipHandoverOutcome.Undecided, CusipHandoverReason.HeldTogether)]
    [InlineData(4, CusipHandoverOutcome.Proven, CusipHandoverReason.CoverPages)]
    public void Judge_HoldersContinueIntoANumberAlreadyInUse_IsUndecided(
        int filersEarlier,
        CusipHandoverOutcome outcome,
        CusipHandoverReason reason
    )
    {
        // Five filers keep their count, and the rest hold round lots, which prove nothing.
        static IReadOnlyDictionary<string, long> Filers(int count, int first = 0) =>
            Enumerable
                .Range(first, count)
                .ToDictionary(filer => $"{filer}", filer => filer < 5 ? 1003L + filer : 500);
        var quarters = UnrecordedCusipRule.ComparedQuarters(
            new(2025, 9, 30),
            new(2025, 12, 10),
            new(2025, 12, 31)
        );
        int[] old = [98, 101, 106, 1, 1, 0, 0];
        int[] next = [36, filersEarlier, 41, 118, 128, 141, 146];
        if (filersEarlier < 5)
            next[0] = 0;
        var continuity = HolderContinuity.Compare(
            quarters.Zip(old).ToDictionary(pair => pair.First, pair => Filers(pair.Second)),
            // 92 of the 106 go on to the next number.
            quarters
                .Zip(next)
                .ToDictionary(
                    pair => pair.First,
                    pair =>
                        pair.First == quarters[3]
                            ? Filers(92).Concat(Filers(26, 200)).ToDictionary()
                            : Filers(pair.Second)
                ),
            quarters[2],
            quarters[3],
            quarters
        );
        _lists[OwnCik] = List(OwnCik);
        Holders(new(continuity.Read, continuity.AreHeldTogether, continuity.IsUsedLate));

        Should(outcome, reason).Bar.Should().Be(CusipHolderBar.CancelledShare);
        (continuity.Read.Common, continuity.Read.SameCount).Should().Be((92, 5));
        continuity.Read.ShownForSuccession.Should().BeTrue();
        continuity.Read.CancelledShare.Should().Be(CancelledShareBar.Passed);
    }

    [Fact]
    public void Judge_TooFewHoldersToTell_DoNotHoldADocumentedProof()
    {
        Holders(new(TooFew));

        Should(CusipHandoverOutcome.Proven, CusipHandoverReason.CoverPages);
    }

    // Succession

    [Fact]
    public void Judge_SuccessorFiledItsNoticeAndHoldersContinue_IsProvenWithThePredecessor()
    {
        Succeed();

        var verdict = Should(CusipHandoverOutcome.Proven, CusipHandoverReason.SuccessionNotice);
        verdict.PredecessorCik.Should().Be(OtherCik);
        verdict.WaitsFor.Should().Be(CusipHolderCondition.Succession);
    }

    [Theory]
    [InlineData(4, 0, null)]
    [InlineData(0, 10, "1/10")]
    public void Judge_SuccessionWithoutFiveHoldersAtTheSameCount_StaysUnlinked(
        int same,
        int atRatio,
        string ratio
    )
    {
        Succeed();
        Holders(new(Continue with { SameCount = same, AtRatio = atRatio, Ratio = ratio }));

        Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.SuccessorUnlinked);
    }

    [Fact]
    public void Judge_NoticeIsTheOldRegistrants_IsNoSuccession()
    {
        Succeed();
        _lists[OwnCik] = List(OwnCik, eightKs: [new(2024, 5, 1)]);
        _lists[OtherCik] = List(OtherCik, notices: [Last], exits: [Last]);

        Should(CusipHandoverOutcome.Refused, CusipHandoverReason.OwnershipFilersNameOther);
    }

    [Fact]
    public void Judge_PredecessorStillTrades_IsRefused()
    {
        Succeed();
        _records.Add((Other, "000007100"));
        _spans.Add(new("000007100", "OTH", new(2020, 1, 1), Last.AddDays(31)));

        Should(CusipHandoverOutcome.Refused, CusipHandoverReason.PredecessorStillListed);
    }

    [Theory]
    [InlineData(-61, CusipHandoverReason.PredecessorNotEnded)]
    [InlineData(-60, CusipHandoverReason.SuccessionNotice)]
    [InlineData(120, CusipHandoverReason.SuccessionNotice)]
    [InlineData(121, CusipHandoverReason.PredecessorNotEnded)]
    public void Judge_PredecessorLeftTheMarket_OnlyAroundTheChangeCounts(
        int days,
        CusipHandoverReason reason
    )
    {
        Succeed();
        _lists[OtherCik] = List(OtherCik, exits: [Last.AddDays(days)]);

        Judge().Reason.Should().Be(reason);
    }

    [Fact]
    public void Judge_PredecessorListUnread_AsksForIt()
    {
        Succeed();
        _lists.Remove(OtherCik);

        var verdict = Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.BankruptcyUnread);
        verdict.FilingListsNeeded.Should().Equal(OtherCik);
        verdict.Unread.Should().Be(CusipUnreadEvidence.PredecessorFilingList);
    }

    [Fact]
    public void Judge_WitnessesNameSeveralPredecessors_IsUndecided()
    {
        Succeed();
        _filings.Clear();
        Names(OtherCik, "71", new(2023, 1, 1));
        Names("3", "72", new(2023, 1, 1));

        Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.PredecessorUnknown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Judge_NobodyNamesThePredecessor_StandsUnlessAnOwnNumberEndedThen(bool ended)
    {
        Succeed();
        _filings.Clear();
        if (ended)
        {
            _records.Add((Issuer, "000008200"));
            _spans.Add(new("000008200", "CO2", Last.AddDays(-20), Last));
        }

        var verdict = Judge();

        verdict
            .Reason.Should()
            .Be(
                ended
                    ? CusipHandoverReason.PredecessorUnknown
                    : CusipHandoverReason.SuccessionNotice
            );
        verdict.HasNoPredecessor.Should().Be(!ended);
    }

    [Fact]
    public void Judge_OlderNumberNamesThePredecessor_InheritsItsCikAlongTheChain()
    {
        Succeed();
        _spans[1] = new(Old, "CO", new(2022, 1, 4), Last);
        _spans.Add(new(Older, "CO", new(2015, 1, 2), new(2022, 1, 3)));
        _cases.Add((Issuer, Older, new(Continue)));
        Names(OtherCik, "71", new(2021, 1, 1), cusip: Older);
        Names(OtherCik, "72", new(2021, 1, 1), cusip: Older);
        _lists[OtherCik] = List(OtherCik, eightKs: [new(2021, 6, 1)], exits: [Last]);

        var verdict = Judge(Older);

        verdict.Outcome.Should().Be(CusipHandoverOutcome.Proven);
        verdict.Proof.Should().Be(CusipHandoverProof.OwnershipFilings);
        verdict.OwnWitnesses.Should().Be(2);
    }

    // Chains

    [Fact]
    public void Judge_NumberItLeadsToWaits_WaitsWithIt()
    {
        AddOlder();
        Holders(null);
        _lists[OwnCik] = List(OwnCik);

        var verdict = Judge(Older);

        verdict.Reason.Should().Be(CusipHandoverReason.ContinuityUnread);
        verdict.WaitsFor.Should().HaveFlag(CusipHolderCondition.Chain);
    }

    [Fact]
    public void Judge_NumberItLeadsToFails_FallsWithIt()
    {
        AddOlder();
        Judge(Older).Outcome.Should().Be(CusipHandoverOutcome.Proven);

        Holders(new(new(400, 400, 100, 1, 0, null)));

        Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.FollowerUnclaimed, Older);
    }

    [Fact]
    public void Judge_ProvenForTwoIssuers_IsNobodys()
    {
        const string otherMain = "000003100";
        _spans.Add(new(otherMain, "OTH", NextDay, new(2026, 11, 30)));
        _spans[1] = new(Old, "CO", First, Last.AddDays(-5));
        _spans.Add(new(Old, "OTH", new(2023, 1, 1), Last));
        _records.Add((Other, otherMain));
        _statements.Add(("OTH", Other, new(2024, 3, 1)));
        _lists[OtherCik] = List(OtherCik, eightKs: [new(2024, 5, 1)]);
        _cases.Add((Other, Old, new(Continue)));

        var verdicts = JudgeAll();

        verdicts.Should().HaveCount(2);
        verdicts
            .Should()
            .OnlyContain(verdict => verdict.Reason == CusipHandoverReason.TwoClaimants);
    }

    // The older number shares the issuer prefix of the one both claim, so that one is no follower.
    [Fact]
    public void Judge_NumberItLeadsToIsProvenForTwoIssuers_IsNotProvenThroughIt()
    {
        const string otherMain = "000003100";
        const string older = "000001200";
        _spans.Add(new(otherMain, "OTH", NextDay, new(2026, 11, 30)));
        _spans[1] = new(Old, "CO", new(2022, 1, 4), Last.AddDays(-5));
        _spans.Add(new(Old, "OTH", new(2023, 1, 1), Last));
        _spans.Add(new(older, "CO", First, new(2022, 1, 3)));
        _records.Add((Other, otherMain));
        _statements.Add(("CO", Issuer, new(2021, 3, 1)));
        _searched.Add(older);
        _lists[OwnCik] = List(OwnCik, eightKs: [new(2024, 5, 1), new(2021, 5, 1)]);
        _lists[OtherCik] = List(OtherCik, eightKs: [new(2024, 5, 1)]);
        _cases.Add((Issuer, older, new(Continue)));
        Should(CusipHandoverOutcome.Proven, CusipHandoverReason.CoverPages, older)
            .NextCusip.Should()
            .Be(Old);

        _statements.Add(("OTH", Other, new(2024, 3, 1)));
        _cases.Add((Other, Old, new(Continue)));

        JudgeAll()
            .Where(verdict => verdict.Cusip == Old)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(verdict => verdict.Reason == CusipHandoverReason.TwoClaimants);
        Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.NoHandover, older)
            .NextCusip.Should()
            .BeNull();
    }

    // Bankruptcy

    [Theory]
    [InlineData(31, CusipHandoverOutcome.Proven, CusipHandoverReason.CoverPages)]
    [InlineData(30, CusipHandoverOutcome.Refused, CusipHandoverReason.Bankruptcy)]
    [InlineData(-400, CusipHandoverOutcome.Refused, CusipHandoverReason.Bankruptcy)]
    [InlineData(-401, CusipHandoverOutcome.Undecided, CusipHandoverReason.BankruptcyOlder)]
    public void Judge_BankruptcyReported_RefusesOnlyNearTheEnd(
        int days,
        CusipHandoverOutcome outcome,
        CusipHandoverReason reason
    )
    {
        _lists[OwnCik] = List(
            OwnCik,
            eightKs: [new(2024, 5, 1)],
            bankruptcies: [Last.AddDays(days)]
        );
        Holders(new(TooFew));

        Should(outcome, reason);
    }

    [Fact]
    public void Judge_BankruptcyBeforeTheFirstDay_AsksForTheHolders()
    {
        _spans[1] = new(Old, "CO", new(2024, 3, 1), Last);
        _statements.Add(("CO", Issuer, new(2024, 4, 1)));
        _lists[OwnCik] = List(OwnCik, bankruptcies: [new(2024, 2, 1)]);

        var verdict = Should(CusipHandoverOutcome.Proven, CusipHandoverReason.CoverPages);
        verdict
            .WaitsFor.Should()
            .Be(CusipHolderCondition.OlderBankruptcy | CusipHolderCondition.NoEightK);
        verdict.Bar.Should().Be(CusipHolderBar.CancelledShare);

        Holders(new(TooFew));
        Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.BankruptcyOlder);
    }

    [Fact]
    public void Judge_NoEightKInReach_AsksForTheHolders()
    {
        _lists[OwnCik] = List(OwnCik);
        Judge().Outcome.Should().Be(CusipHandoverOutcome.Proven);

        // Shown, but not by half of the old holders.
        Holders(new(Continue with { Before = 31 }));
        Should(CusipHandoverOutcome.Undecided, CusipHandoverReason.NoInsolvencySource);
    }

    [Theory]
    [InlineData(true, CusipHandoverOutcome.Proven, CusipHandoverReason.CoverPages)]
    [InlineData(false, CusipHandoverOutcome.Undecided, CusipHandoverReason.RatioUnexplained)]
    public void Judge_HoldersContinueAtARatioWhereTheShareMayBeCancelled_NeedsItExplained(
        bool explained,
        CusipHandoverOutcome outcome,
        CusipHandoverReason reason
    )
    {
        _lists[OwnCik] = List(OwnCik);
        Holders(new(new(20, 20, 15, 0, 6, "1/10"), IsRatioExplained: explained));

        Should(outcome, reason);
    }

    [Theory]
    [InlineData(0, 30, CusipHandoverReason.CoverPages)]
    // Read back to the last 400 days, not to the first day.
    [InlineData(400, 30, CusipHandoverReason.BankruptcyUnread)]
    [InlineData(399, 30, CusipHandoverReason.BankruptcyUnread)]
    [InlineData(0, 29, CusipHandoverReason.BankruptcyUnread)]
    public void Judge_FilingListNotReadFarEnough_IsNeverTakenAsNoBankruptcy(
        int daysBack,
        int daysAfter,
        CusipHandoverReason reason
    )
    {
        _lists[OwnCik] = List(OwnCik, eightKs: [new(2024, 5, 1)]) with
        {
            From = daysBack == 0 ? DateOnly.MinValue : Last.AddDays(-daysBack),
            Through = Last.AddDays(daysAfter),
        };
        Holders(new(TooFew));

        var verdict = Judge();

        verdict.Reason.Should().Be(reason);
        verdict
            .FilingListsNeeded.Should()
            .HaveCount(reason == CusipHandoverReason.CoverPages ? 0 : 1);
    }

    private void Succeed()
    {
        _statements.Clear();
        Names(OtherCik, "71", new(2023, 1, 1));
        Names(OtherCik, "72", new(2023, 1, 1));
        _lists[OwnCik] = List(OwnCik, notices: [Last]);
        _lists[OtherCik] = List(OtherCik, exits: [Last]);
    }

    private void AddOlder()
    {
        _spans[1] = new(Old, "CO", new(2022, 1, 4), Last);
        _spans.Add(new(Older, "CO", First, new(2022, 1, 3)));
        _statements.Add(("CO", Issuer, new(2021, 3, 1)));
        _lists[OwnCik] = List(OwnCik, eightKs: [new(2024, 5, 1), new(2021, 5, 1)]);
        _cases.Add((Issuer, Older, new(Continue)));
    }

    private void Holders(UnrecordedHolders holders) => _cases[0] = (Issuer, Old, holders);

    private void Names(
        string company,
        string filers,
        DateOnly filedOn,
        bool isStored = true,
        string cusip = Old
    ) => _filings.Add((cusip, new(filedOn, company, filers.Split(' ').ToHashSet(), isStored)));

    // Whole, and long past every window.
    private static RegistrantFilingList List(
        string cik,
        IReadOnlyCollection<DateOnly> eightKs = null,
        IReadOnlyCollection<DateOnly> bankruptcies = null,
        IReadOnlyCollection<DateOnly> notices = null,
        IReadOnlyCollection<DateOnly> exits = null
    ) =>
        new(
            cik,
            DateOnly.MinValue,
            new(2026, 11, 30),
            [.. eightKs ?? [], .. notices ?? []],
            bankruptcies ?? [],
            notices ?? [],
            exits ?? [],
            null
        );

    private UnrecordedVerdict Should(
        CusipHandoverOutcome outcome,
        CusipHandoverReason reason,
        string cusip = Old
    )
    {
        var verdict = Judge(cusip);
        (verdict.Outcome, verdict.Reason).Should().Be((outcome, reason));
        return verdict;
    }

    private UnrecordedVerdict Judge(string cusip = Old) =>
        JudgeAll().Single(verdict => verdict.Cusip == cusip && verdict.IssuerId == Issuer);

    private IReadOnlyList<UnrecordedVerdict> JudgeAll()
    {
        var archive = new CusipSpanArchive(_spans);
        var statements = new SymbolStatements();
        foreach (var (symbol, issuerId, filedOn) in _statements)
            statements.Add(symbol, issuerId, filedOn);
        var common = new CusipClassReading(
            ListedSecurityType.CommonShares,
            string.Empty,
            false,
            CusipClassSource.Registration
        );
        CusipHandoverEvidence Evidence(
            Guid id,
            string ticker,
            string main,
            IReadOnlySet<string> ciks
        ) =>
            new()
            {
                IssuerId = id,
                MainTicker = ticker,
                MainCusip = main,
                Archive = archive,
                OwnCiks = ciks,
                Registrations = new[] { "CO", "CO2", "OTH" }.ToDictionary(
                    symbol => symbol,
                    symbol => new RegisteredSecurity(
                        symbol,
                        "Common Stock",
                        ListedSecurityType.CommonShares,
                        false,
                        symbol
                    )
                ),
            };
        return UnrecordedVerdictRule.Judge(
            new UnrecordedVerdictEvidence
            {
                Archive = archive,
                Issuers = new Dictionary<Guid, CusipHandoverEvidence>
                {
                    [Issuer] = Evidence(Issuer, "CO", Main, _ownCiks),
                    [Other] = Evidence(Other, "OTH", "000003100", new HashSet<string> { OtherCik }),
                },
                Statements = statements,
                OwnCusips = _records.ToLookup(row => row.IssuerId, row => row.Cusip),
                CusipHolders = _records.ToLookup(row => row.Cusip, row => row.IssuerId),
                CikHolders = new[] { (OwnCik, Issuer), (OtherCik, Other) }.ToLookup(
                    row => row.Item1,
                    row => row.Item2
                ),
                Recorded = new Dictionary<(Guid, string), string>
                {
                    [(Issuer, Main)] = "main",
                    [(Other, "000003100")] = "main",
                },
                OwnershipFilings = _filings.ToLookup(row => row.Cusip, row => row.Filing),
                SearchedCusips = _searched,
                FilingLists = _lists,
                LeavingCusips = _leaving.ToLookup(row => row.IssuerId, row => row.Cusip),
                Withdrawn = _withdrawn,
            },
            _cases.Select(row => new UnrecordedVerdictCase(
                row.IssuerId,
                row.Cusip,
                row.IssuerId == Issuer ? _symbol : "OTH",
                common,
                IsFollowed: _isFollowed,
                row.Holders
            ))
        );
    }
}
