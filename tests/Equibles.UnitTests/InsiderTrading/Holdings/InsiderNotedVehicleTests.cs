using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.InsiderTrading.Repositories.Holdings;
using Equibles.InsiderTrading.Repositories.Holdings.Models;

namespace Equibles.UnitTests.InsiderTrading.Holdings;

// Blocks whose nature of ownership only says "See footnote", so the note alone tells them apart.
public class InsiderNotedVehicleTests
{
    public static TheoryData<string> Companies =>
        [.. RecordedInsiderFilings.All.Select(recorded => recorded.Company)];

    [Theory]
    [MemberData(nameof(Companies))]
    public void Count_RecordedFilingsOfOneInsider_CountsEveryBlockOnce(string company)
    {
        var recorded = RecordedInsiderFilings.Of(company);
        foreach (var filing in recorded.Filings)
        {
            var stated = filing
                .Rows.Where(row => row.Nature == (int)OwnershipNature.Indirect)
                .Select(row => row.After)
                .ToList();
            filing
                .Balances.Where(balance => !stated.Remove(balance))
                .Should()
                .BeEmpty($"{filing.Accession} states every balance the case is about");
        }

        var count = RecordedInsiderFilings.Count(recorded.Filings.Select(filing => filing.Build()));

        count.Should().Be(new InsiderHoldingsCount(recorded.Shares, recorded.LowestShares));
    }

    [Fact]
    public void Resolve_NamedTrustsOfOneSizeReceiveNoShares_BothReadersKeepBoth()
    {
        var filing = RecordedInsiderFilings.Of("SiTime").Filings.Single().Build();

        InsiderPositionBalances
            .Resolve(filing.Rows)
            .Rows.Sum(row => row.SharesOwnedAfter)
            .Should()
            .Be(345_544 + 62_699);
        RecordedInsiderFilings.Count([filing]).Shares.Should().Be(345_544 + 62_699);
    }

    [Theory]
    // Nine signers. Versant VII closes at 952,802; the sales that start there cite Versant VI, which
    // also holds directly. Its possible repeat of those direct shares (900,807) is not doubted twice.
    [InlineData(1, 3_969_968, 3_017_166)]
    // With the filing before it, and not a word of the one after.
    [InlineData(2, 3_969_968, 3_017_166)]
    // The filing after it states every vehicle again, from its own day on.
    [InlineData(3, 2_881_862, 2_881_862)]
    public void Count_ARecordedFilingNamesAnotherFundMidway_BoundsBothReadings(
        int known,
        long shares,
        long lowest
    )
    {
        var filings = RecordedInsiderFilings.Of("LENZ Therapeutics").Filings;
        var contested = filings[1].Build();

        var count = RecordedInsiderFilings.Count(
            known == 1 ? [contested] : filings.Take(known).Select(filing => filing.Build())
        );

        (count.Shares, count.LowestShares).Should().Be((shares, lowest));
        count.ContestedBalances.Should().Be(known == 3 ? 0 : 1);
        // The reader that leaves the notes aside stays as it is.
        InsiderPositionBalances
            .Resolve(contested.Rows)
            .Rows.Sum(row => row.SharesOwnedAfter)
            .Should()
            .Be(3_017_166);
    }

    [Theory]
    // One of two trusts whose names differ only behind the word "trust".
    [InlineData("MaxLinear", "0001288469-25-000015", 295_727)]
    // One person's trust of two with one name, for different beneficiaries.
    [InlineData("Thor Industries", "0001415889-24-029401", 124_000)]
    [InlineData("Sonida Senior Living", "0000895345-24-000476", 1_565_481)]
    [InlineData("GeneDx", "0000919574-25-005084", 3_007_164)]
    // Two trusts of equal size whose names differ by initials.
    [InlineData("Upstart", "0001647639-25-000059", 126_057)]
    // Three trusts under one full name, told apart only by their short names.
    [InlineData("New Mountain Finance", "0001104659-25-091289", 855_000)]
    [InlineData("Dyne", "0000950170-24-134961", 62_301)]
    [InlineData("Clarivate", "0000950103-24-016687", 12_259_847)]
    public void Count_ALaterFilingRestatesOneNamedVehicle_KeepsTheOthers(
        string company,
        string accession,
        long restated
    )
    {
        var filing = RecordedInsiderFilings
            .Of(company)
            .Filings.Single(candidate => candidate.Accession == accession);
        var all = RecordedInsiderFilings.Count([filing.Build()]);

        var count = RecordedInsiderFilings.Count([filing.Build(), filing.Restate(restated)]);

        count.Shares.Should().Be(all.Shares);
    }

    [Fact]
    public void Count_ALaterFilingClosesOneVehicle_LeavesTheJointHolding()
    {
        var notes = new Dictionary<string, string>
        {
            ["F1"] = "The shares are held jointly by Mr. Doe and Ms. Doe.",
            ["F2"] = "The shares are held by the Doe 2015 Trust, of which Mr. Doe is a trustee.",
        };
        var count = Count(
            Filing("2026-06-01", notes, Held(1_000_756, "F1"), Held(11_340_600, "F2")),
            Filing("2026-08-17", notes, Held(0, "F2").Sold(11_340_600))
        );

        count.Shares.Should().Be(1_000_756);
    }

    [Fact]
    public void Count_TwoFilingsUseOneShortNameForTwoVehicles_KeepsBoth()
    {
        var count = Count(
            Filing(
                "2026-05-01",
                new() { ["F1"] = "Held directly by Alder Capital Fund, L.P. (\"AC\")." },
                Held(1_000, "F1")
            ),
            Filing(
                "2026-06-01",
                new() { ["F1"] = "Held directly by Aspen Capital Fund, L.P. (\"AC\")." },
                Held(2_000, "F1")
            )
        );

        // Nothing says where the second fund's shares came from, so the first's stay in doubt.
        count.Should().Be(new InsiderHoldingsCount(3_000, 2_000));
    }

    [Fact]
    public void Count_ANoteElsewhereInTheFilingDefinesTheShortName_ReadsItsVehicle()
    {
        var count = Count(
            Filing(
                "2026-05-01",
                new() { ["F1"] = "The shares are held directly by Doe Ventures B.V." },
                Held(5_462_846, "F1")
            ),
            Filing(
                "2026-06-01",
                new()
                {
                    ["F1"] = "Sold by Doe Ventures B.V. (\"DoeCo\") at several prices.",
                    ["F2"] = "The shares are held directly by DoeCo.",
                },
                Held(4_774_058, "F2")
            )
        );

        count.Should().Be(new InsiderHoldingsCount(4_774_058, 4_774_058));
    }

    [Fact]
    public void Count_ALaterUnnamedTradeStartsFromTheOmittedBalance_ContinuesIt()
    {
        var count = Count(
            FamilyTrust(100_000),
            Filing(
                "2026-06-01",
                new() { ["F1"] = "The shares are held by a family trust." },
                Held(90_000, "F1").Sold(10_000)
            )
        );

        count.Should().Be(new InsiderHoldingsCount(90_000, 90_000));
    }

    [Fact]
    public void Count_ALaterUnnamedRowOnlyMayBeTheOmittedVehicle_LeavesItInDoubt()
    {
        // A grant to the person is no proof that the trust's block became it.
        var count = Count(
            FamilyTrust(100_000),
            Filing(
                "2026-06-01",
                new() { ["F1"] = "Represents restricted stock." },
                Held(5_000, "F1").Bought(1_000)
            )
        );

        count.Should().Be(new InsiderHoldingsCount(105_000, 5_000));
    }

    [Fact]
    public void Count_OneRiseCouldBeEitherOfTwoOmittedTrusts_KeepsBothAndDoubtsOne()
    {
        var notes = new Dictionary<string, string>
        {
            ["F1"] = "The shares are held by the Alder Family Trust.",
            ["F2"] = "The shares are held by the Birch Family Trust.",
        };
        var count = Count(
            Filing(
                "2026-05-01",
                notes,
                Row(OwnershipNature.Direct, null, 50_000),
                Held(10_000, "F1"),
                Held(10_000, "F2")
            ),
            // Opens at 60,000: 10,000 more than it closed.
            Filing("2026-06-01", [], Row(OwnershipNature.Direct, null, 61_000).Bought(1_000))
        );

        count.Should().Be(new InsiderHoldingsCount(81_000, 71_000));
    }

    [Fact]
    public void Count_OneNamedRowFollowsTwoEqualUnnamedBalances_KeepsTheOther()
    {
        var notes = new Dictionary<string, string>
        {
            ["F1"] = "The shares are held by a family trust.",
            ["F2"] = "The shares are held by another family trust.",
        };
        var count = Count(
            Filing("2026-05-01", notes, Held(10_000, "F1"), Held(10_000, "F2")),
            Filing(
                "2026-06-01",
                new() { ["F1"] = "The shares are held by the Alder Family Trust." },
                Held(10_000, "F1")
            )
        );

        count.Shares.Should().Be(20_000);
    }

    [Theory]
    [InlineData("Includes 5,000 Class B shares held by Alder LLC.", 17_000)]
    [InlineData("The reporting person holds no shares of Class B stock through Alder LLC.", 17_000)]
    [InlineData("The reporting person holds no shares through Alder LLC.", 17_000)]
    [InlineData("The reporting person holds no shares of Class A stock through Alder LLC.", 5_000)]
    public void Count_ALaterNoteIsOnAnotherClass_LeavesTheOmittedClassAlone(
        string note,
        long shares
    )
    {
        var count = Count(
            Filing(
                "2026-05-01",
                new() { ["F1"] = "The shares are held by Alder LLC." },
                OfClass("A", Held(12_000, "F1"))
            ),
            Filing("2026-06-01", new() { ["F1"] = note }, OfClass("B", Held(5_000, "F1")))
        );

        count.Shares.Should().Be(shares);
    }

    [Theory]
    [InlineData("Includes 5,575 shares received from the termination of the Doe 2024 GRAT.")]
    [InlineData("Includes 5,575 shares distributed to her from the Doe 2024 GRAT.")]
    [InlineData("The reporting person indirectly owned no shares through the Doe 2024 GRAT.")]
    public void Count_ALaterNoteSaysWhereAVehiclesSharesWent_CountsThemOnce(string note)
    {
        var direct = Row(OwnershipNature.Direct, null, 105_935);
        direct.BalanceFootnoteIds = ["F1"];
        var count = Count(
            Filing(
                "2026-05-01",
                new() { ["F1"] = "Shares held by the Doe 2024 GRAT, of which she is trustee." },
                Held(5_575, "F1")
            ),
            Filing("2026-06-01", new() { ["F1"] = note }, direct)
        );

        count.Should().Be(new InsiderHoldingsCount(105_935, 105_935));
    }

    [Theory]
    [InlineData("Held by the Jane Doe Trust dated 10/5/09.", "JANE DOE TRUST DATED 10 5 2009")]
    [InlineData("Held by the Jane Doe Trust dtd 10/5/2009.", "JANE DOE TRUST DATED 10 5 2009")]
    [InlineData(
        "Shares held by Jane Doe Trust #2 dtd 07/14/2023",
        "JANE DOE TRUST 2 DATED 7 14 2023"
    )]
    [InlineData(
        "The shares are held by the Jane Doe Trust for the benefit of the reporting person's children.",
        "JANE DOE TRUST FOR THE BENEFIT OF THE REPORTING PERSONS CHILDREN"
    )]
    [InlineData("Acme Fund II, L.P. is the record holder of the shares.", "ACME FUND II LP")]
    [InlineData("By MJR-VPF LLC, an entity controlled by the Reporting Person.", "MJR VPF LLC")]
    [InlineData("Acme Fund III", "ACME FUND III")]
    [InlineData("By John Smith III", "JOHN SMITH III")]
    [InlineData("John Smith III", null)]
    // Two holders, a group, a kind of holder, and a count that is not the balance's.
    [InlineData("The shares are held by Acme Fund I, L.P. and Acme Fund II, L.P.", null)]
    [InlineData("The shares are held by the Acme Investment Funds.", null)]
    [InlineData(
        "The shares are owned by the L1 Long Short Fund Limited, the L1 Capital Long Short Fund, and the L1 Capital Long Short (Master) Fund, all managed by L1 Capital Pty Ltd.",
        null
    )]
    [InlineData(
        "Consists of shares that are held by Acme Management LP (\"Acme\") or by the funds and other investment vehicles for which Acme serves as investment advisor.",
        null
    )]
    [InlineData("The shares are held by Acme Fund LP (\"Acme\"), Birch Fund LP (\"Birch\").", null)]
    [InlineData("Held by Acme GP LLC, the General Partner of Acme Fund LP.", "ACME GP LLC")]
    // The second holds through the first.
    [InlineData(
        "The shares are owned directly by Acme Fund LP (\"Acme\") and indirectly by John Doe as the managing member of Doe Value LLC.",
        "ACME FUND LP"
    )]
    [InlineData("The shares are held by a limited liability company he controls.", null)]
    [InlineData("Includes 400 shares held by Acme Fund II, L.P.", null)]
    [InlineData("This statement shall not be deemed an admission that he owns the shares.", null)]
    [InlineData("Notes are included on Exhibit 99.1 hereto.", null)]
    public void Read_TakesAnExactNameThatHoldsTheWholeBalance(string note, string expected) =>
        InsiderNotedVehicle
            .Read([note], 1_000, InsiderVehicleAliases.None)
            .Name.Should()
            .Be(expected);

    [Fact]
    public void Read_TwoNotesOfOneFilingGiveAShortNameToTwoFunds_NamesNeither()
    {
        string[] notes =
        [
            "Bought by Aspen Capital Fund, L.P. (\"AC\").",
            "Bought by Alder Capital Fund, L.P. (\"AC\"). The shares are held by AC.",
        ];
        var aliases = new InsiderVehicleAliases(
            InsiderVehicleNames.Definitions(notes),
            new HashSet<string>()
        );

        InsiderNotedVehicle.Read([notes[1]], 1_000, aliases).Name.Should().BeNull();
    }

    private static InsiderHoldingsCount Count(params InsiderHoldingsFiling[] filings) =>
        RecordedInsiderFilings.Count(filings);

    [Fact]
    public void Count_ARowWithoutNotesInAnotherClass_TakesNoVehicleFromTheFirst()
    {
        var notes = new Dictionary<string, string>
        {
            ["F1"] = "The shares are held by the Alder Family Trust.",
        };
        var unnoted = OfClass("B", Held(3_000, "F1"));
        unnoted.OwnershipNatureFootnoteIds = [];
        var count = Count(
            Filing("2026-05-01", notes, OfClass("A", Held(12_000, "F1")), unnoted),
            // Restates the trust's Class B block: were the unnoted row its own, this would replace it.
            Filing(
                "2026-06-01",
                notes,
                OfClass("A", Held(12_000, "F1")),
                OfClass("B", Held(700, "F1"))
            )
        );

        count.Should().Be(new InsiderHoldingsCount(15_700, 12_700));
    }

    [Fact]
    public void Count_OneFilingSpellsItsPointerTwoWays_FollowsOneRunningBalance()
    {
        var notes = new Dictionary<string, string>
        {
            ["F1"] = "The shares are held by a family trust.",
        };
        var first = Held(101_973, "F1").Bought(101_973);
        first.NatureOfOwnership = "See footnote (1)";
        var second = Held(102_000, "F1").Bought(27);
        second.NatureOfOwnership = "See Footnotes";

        Count(Filing("2026-05-01", notes, first, second)).Shares.Should().Be(102_000);
    }

    [Fact]
    public void Count_RowsAreListedNewestFirst_ClosesAtTheNewestTradeDay()
    {
        var notes = new Dictionary<string, string>
        {
            ["F1"] = "The shares are held by the Alder Family Trust.",
        };
        var filing = Filing(
            "2026-05-10",
            notes,
            Held(8_000, "F1").Sold(1_000),
            Held(9_000, "F1").Sold(1_000)
        );
        filing.Rows[1].TransactionDate = filing.Rows[0].TransactionDate.AddDays(-1);
        StateAmounts(filing);

        Count(filing).Should().Be(new InsiderHoldingsCount(8_000, 8_000));
    }

    public static TheoryData<string> Notes =>
        [
            // Named exactly, and naming nobody: accession 0001628280-25-055938, sales of 5, 8 and 5
            // December with the balances stated down the page.
            "The shares are held by the Alder Family Trust.",
            "The shares are held by a family trust.",
        ];

    [Theory]
    [MemberData(nameof(Notes))]
    public void Count_TheFormsOwnOrderIsProven_BothReadersCloseWhereItEnds(string note)
    {
        var filing = SoldDownThePage(note);

        var count = Count(filing);

        count.Should().Be(new InsiderHoldingsCount(2_048_273, 2_048_273));
        InsiderPositionBalances
            .Resolve(filing.Rows)
            .Rows.Should()
            .ContainSingle()
            .Which.SharesOwnedAfter.Should()
            .Be(2_048_273);
    }

    [Fact]
    public void Count_TheFormsOwnOrderIsProven_OpensWhereItsFirstTradeStarted()
    {
        // Listed 8 before 5 December. Only the listed first trade starts from the trust's 1,000.
        var later = Filing(
            "2025-12-08",
            new() { ["F1"] = "The shares are held by a family trust." },
            Held(900, "F1").Sold(100),
            Held(700, "F1").Sold(200)
        );
        later.Rows[1].TransactionDate = new DateOnly(2025, 12, 5);
        StateAmounts(later);
        var count = Count(
            Filing(
                "2025-11-01",
                new() { ["F1"] = "The shares are held by the Alder Family Trust." },
                Held(1_000, "F1")
            ),
            later
        );

        count.Should().Be(new InsiderHoldingsCount(700, 700));
    }

    [Theory]
    // Another class, or another note, is another balance: no order runs through both.
    [InlineData("Class B Common Stock", "F1")]
    [InlineData("Class A Common Stock", "F2")]
    public void Count_RowsOfTwoBalancesInterleave_ProveNoOrderTogether(string title, string note)
    {
        var notes = new Dictionary<string, string>
        {
            ["F1"] = "The shares are held by a family trust.",
            ["F2"] = "The shares are held by another family trust.",
        };
        var filing = Filing(
            "2025-12-08",
            notes,
            OfClass("A", Held(900, "F1").Sold(100)),
            Held(5_000, note).Sold(1_000),
            OfClass("A", Held(800, "F1").Sold(100))
        );
        filing.Rows[1].SecurityTitle = title;
        filing.Rows[0].TransactionDate = filing.Rows[0].TransactionDate.AddDays(-3);

        var count = Count(filing);

        count.Shares.Should().Be(5_800);
        InsiderPositionBalances
            .Resolve(filing.Rows)
            .Rows.Sum(row => row.SharesOwnedAfter)
            .Should()
            .Be(5_800);
    }

    [Fact]
    public void Count_TwoNumberedPointersCiteNoIds_BothReadersKeepBothBalances()
    {
        var first = Held(10_000, "F1").Sold(500);
        first.NatureOfOwnership = "See footnote (1)";
        first.OwnershipNatureFootnoteIds = [];
        var second = Held(4_000, "F2").Sold(700);
        second.NatureOfOwnership = "See footnote (2)";
        second.OwnershipNatureFootnoteIds = [];
        var filing = Filing("2026-05-01", [], first, second);

        Count(filing).Shares.Should().Be(14_000);
        InsiderPositionBalances
            .Resolve(filing.Rows)
            .Rows.Sum(row => row.SharesOwnedAfter)
            .Should()
            .Be(14_000);
    }

    [Fact]
    public void Count_NeitherOrderIsProven_BothReadersCountItOnceAndCloseByDay()
    {
        var filing = SoldDownThePage("The shares are held by a family trust.");
        filing.Rows[1].Shares -= 1;
        StateAmounts(filing);

        var count = Count(filing);
        var closings = InsiderPositionBalances.Resolve(filing.Rows);

        count.UndecidedOrders.Should().Be(1);
        closings.UndecidedOrders.Should().Be(1);
        count.Shares.Should().Be(closings.Rows.Sum(row => row.SharesOwnedAfter));
        count.Shares.Should().Be(2_123_273);
    }

    public static TheoryData<long, decimal?, bool> Openings =>
        new()
        {
            { 1_500, 1_500m, true },
            // Not read from a document yet, or filed with a fraction: the stored balances still meet.
            { 1_500, null, true },
            { 1_500, 1_500.6m, true },
            // Within the share every reader allows for rounding, then beyond it.
            { 1_501, 1_501m, true },
            { 1_502, 1_502m, false },
        };

    [Theory]
    [MemberData(nameof(Openings))]
    public void Count_OneNamedTrustStartsWhereAnotherClosed_CountsBothAndDoubtsTheEarlier(
        long opening,
        decimal? filed,
        bool isContested
    )
    {
        // Birch also holds directly, which does not say that it holds nothing else.
        var direct = Row(OwnershipNature.Direct, null, 5_000);
        direct.OwnershipNatureFootnoteIds = ["F2"];
        var earlier = Held(1_500, "F1").Sold(100);
        earlier.FiledSharesAfter = filed;
        var later = Held(opening - 300, "F2").Sold(300);

        var count = Count(Filing("2026-05-01", NamedTrusts, direct, earlier, later));

        count.Shares.Should().Be(5_000 + 1_500 + opening - 300, "a name is never overruled");
        (count.Shares - count.LowestShares).Should().Be(isContested ? 1_500 : 0);
        count.ContestedBalances.Should().Be(isContested ? 1 : 0);
    }

    [Fact]
    public void Count_NamedTrustsStartWhereOneClosed_DoubtsItsSharesOnce()
    {
        var count = Count(
            Filing(
                "2026-05-01",
                NamedTrusts,
                Held(1_500, "F1").Sold(100),
                Held(1_400, "F2").Sold(100),
                Held(1_300, "F3").Sold(200)
            )
        );

        (count.Shares, count.LowestShares).Should().Be((4_200, 2_700));
        count.ContestedBalances.Should().Be(1);
    }

    [Fact]
    public void Count_ATrustCouldStartFromEitherOfTwo_DoubtsNeither()
    {
        var count = Count(
            Filing(
                "2026-05-01",
                NamedTrusts,
                Held(1_500, "F1").Sold(100),
                Held(1_500, "F3").Sold(200),
                Held(1_200, "F2").Sold(300)
            )
        );

        (count.Shares, count.LowestShares).Should().Be((4_200, 4_200));
    }

    private static Dictionary<string, string> NamedTrusts =>
        new()
        {
            ["F1"] = "The shares are held by the Alder Family Trust.",
            ["F2"] = "The shares are held by the Birch Family Trust.",
            ["F3"] = "The shares are held by the Cedar Family Trust.",
        };

    [Fact]
    public void Count_TheExactAmountsWereNeverRead_BothReadersGoByDay()
    {
        // Stored before they were kept: whole numbers that would chain are no proof.
        var filing = SoldDownThePage("The shares are held by a family trust.");
        foreach (var row in filing.Rows)
            row.FiledShares = row.FiledSharesAfter = null;

        var count = Count(filing);
        var closings = InsiderPositionBalances.Resolve(filing.Rows);

        count.Shares.Should().Be(2_123_273);
        closings.Rows.Single().SharesOwnedAfter.Should().Be(2_123_273);
        (count.UndecidedOrders, closings.UndecidedOrders).Should().Be((1, 1));
    }

    private static void StateAmounts(InsiderHoldingsFiling filing)
    {
        foreach (var row in filing.Rows)
            (row.FiledShares, row.FiledSharesAfter) = (row.Shares, row.SharesOwnedAfter);
    }

    private static InsiderHoldingsFiling SoldDownThePage(string note)
    {
        var filing = Filing(
            "2025-12-08",
            new() { ["F1"] = note },
            Held(2_153_272, "F1").Sold(500_000),
            Held(2_123_273, "F1").Sold(29_999),
            Held(2_048_273, "F1").Sold(75_000)
        );
        filing.Rows[0].TransactionDate = new DateOnly(2025, 12, 5);
        filing.Rows[2].TransactionDate = new DateOnly(2025, 12, 5);
        StateAmounts(filing);
        return filing;
    }

    [Fact]
    public void Count_AnAmendmentAddsAnotherNamedVehicle_KeepsTheOriginalsVehicle()
    {
        var notes = new Dictionary<string, string>
        {
            ["F1"] = "The shares are held by the Alder Family Trust.",
            ["F2"] = "The shares are held by the Birch Family Trust.",
        };
        var original = Filing("2026-05-01", notes, Held(10_000, "F1"));
        var amendment = Filing("2026-05-20", notes, Held(4_000, "F2"));
        amendment.Rows[0].IsAmendment = true;

        var count = Count(OfFamily(original), OfFamily(amendment));

        count.Should().Be(new InsiderHoldingsCount(14_000, 14_000));
    }

    private static InsiderHoldingsFiling OfFamily(InsiderHoldingsFiling filing) =>
        new()
        {
            OwnerCik = filing.OwnerCik,
            OwnerName = filing.OwnerName,
            ReportingOwners = filing.ReportingOwners,
            Notes = filing.Notes,
            Rows = filing.Rows,
            Family = "one report",
        };

    private static InsiderHoldingsFiling FamilyTrust(long owned) =>
        Filing(
            "2026-05-01",
            new() { ["F1"] = "The shares are held by the Jane Doe Family Trust." },
            Held(owned, "F1")
        );

    private static InsiderHoldingsFiling Filing(
        string filed,
        Dictionary<string, string> notes,
        params InsiderTransaction[] rows
    ) =>
        new TestFiling("100", "Doe Jane", DateOnly.Parse(filed), rows)
            .With(notes)
            .Build(DateOnly.Parse(filed).DayNumber % 1_000_000);

    private static InsiderTransaction OfClass(string shareClass, InsiderTransaction row)
    {
        row.SecurityTitle = $"Class {shareClass} Common Stock";
        return row;
    }

    private static InsiderTransaction Held(long owned, string note)
    {
        var row = Row(OwnershipNature.Indirect, "See footnote", owned);
        row.OwnershipNatureFootnoteIds = [note];
        return row;
    }

    private static InsiderTransaction Row(OwnershipNature nature, string stated, long owned) =>
        new()
        {
            SecurityTitle = "Common Stock",
            SharesOwnedAfter = owned,
            Shares = owned,
            TransactionCode = TransactionCode.Holding,
            OwnershipNature = nature,
            NatureOfOwnership = stated,
        };
}
