using Equibles.CorporateActions.Data.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings;
using Equibles.InsiderTrading.Repositories.Holdings.Models;

namespace Equibles.UnitTests.InsiderTrading.Holdings;

// The rows are those of the recorded filings behind the stored totals of 30 September 2026, where
// one holding was counted once per insider who reported it.
public class InsiderHoldingsTests
{
    private const string Common = "Common Stock";

    [Fact]
    public void Count_FamilyMembersReportThePartnershipsBlock_CountsItOnce()
    {
        // HCA: the partnership files directly, its members "By Hercules Holding II".
        var count = Count(
            Filing("1392780", "HERCULES HOLDING II", "2026-02-10", Direct(32_282_889)),
            Filing(
                "900596",
                "FRIST THOMAS F JR",
                "2026-02-10",
                Direct(478_955),
                Indirect("By Hercules Holding II", 32_282_889)
            ),
            Filing(
                "1510966",
                "Elcan Patricia F",
                "2026-02-10",
                Direct(41_052),
                Indirect("By Hercules Holding II", 32_282_889)
            )
        );

        count.Should().Be(new InsiderHoldingsCount(32_802_896, 32_802_896));
    }

    [Fact]
    public void Count_SpousesNamedInEachOthersNotes_CountsEachDirectBalanceOnce()
    {
        // Hour Loop.
        var count = Count(
            Filing(
                    "1904116",
                    "Lai Sam",
                    "2026-07-02",
                    Direct(16_681_657),
                    Indirect("By spouse", 16_681_657, "F1")
                )
                .With(notes: new() { ["F1"] = HourLoopNote("Sau Kuen Yu, Mr. Lai's") }),
            Filing(
                    "1903992",
                    "Yu Sau Kuen",
                    "2026-07-02",
                    Direct(16_681_657),
                    Indirect("By spouse", 16_681_657, "F1")
                )
                .With(notes: new() { ["F1"] = HourLoopNote("Sam Lai, Ms. Yu's") })
        );

        count.Should().Be(new InsiderHoldingsCount(33_363_314, 33_363_314));
    }

    [Fact]
    public void Count_SpousesWhoseNotesWereNotRead_LeavesTheFloatOpen()
    {
        var count = Count(
            Filing(
                "1904116",
                "Lai Sam",
                "2026-07-02",
                Direct(16_681_657),
                Indirect("By spouse", 16_681_657)
            ),
            Filing(
                "1903992",
                "Yu Sau Kuen",
                "2026-07-02",
                Direct(16_681_657),
                Indirect("By spouse", 16_681_657)
            )
        );

        count.Shares.Should().Be(66_726_628, "nothing read proves the repeat");
        count.LeavesFloatOpen(35_199_820).Should().BeTrue();
    }

    [Fact]
    public void Count_JointFilingsNameOneHolderAtTwoDates_CountsTheNewestClosing()
    {
        // Lexicon: the February filers and the April filers both report Artal's block.
        var note = "These securities are directly held by Artal Participations S.a r.l.";
        var artal = ("2048403", "Artal Participations S.a r.l.");
        var count = Count(
            Filing(
                    "1512762",
                    "Invus Global Management, LLC",
                    "2026-02-04",
                    Indirect("See Footnotes", 154_734_327, "F4")
                )
                .With(notes: new() { ["F4"] = note }, signers: [artal]),
            Filing(
                    "2048403",
                    artal.Item2,
                    "2026-05-08",
                    Indirect("See Footnotes", 175_156_062, "F2").Bought(20_421_735)
                )
                .With(notes: new() { ["F2"] = note }, signers: [("1053890", "DEBBANE RAYMOND")])
        );

        count.Should().Be(new InsiderHoldingsCount(175_156_062, 175_156_062));
    }

    [Fact]
    public void Count_NotesNameSeveralHolders_KeepsBothAndLeavesTheFloatOpen()
    {
        // InnovAge: the note names the record holder and the filer's own affiliates, so it proves
        // no single holder, but both filings report the same block.
        var count = Count(
            Filing("1844765", "TCO GROUP HOLDINGS, L.P.", "2026-09-28", Direct(102_576_555)),
            Filing(
                    "1850001",
                    "IGNITE AGGREGATOR LP",
                    "2026-09-28",
                    Indirect("See Footnotes", 102_576_555, "F2")
                )
                .With(
                    notes: new()
                    {
                        ["F2"] =
                            "Represents shares of common stock held directly by TCO Group Holdings, L.P. "
                            + "Ignite GP, Inc. serves as the general partner of Ignite Aggregator LP.",
                    },
                    signers: [("1850002", "Ignite GP, Inc.")]
                )
        );

        count.Shares.Should().Be(205_153_110);
        count.LowestShares.Should().Be(102_576_555);
    }

    [Fact]
    public void Count_DirectorsWithEqualGrants_AreSeparateHoldings()
    {
        var count = Count(
            Filing("1", "Smith Jane", "2026-06-01", Direct(53_696)),
            Filing("2", "Jones Robert", "2026-06-01", Direct(53_696)),
            Filing("3", "Brown Mary", "2026-06-01", Indirect("By Trust", 53_696)),
            Filing("4", "White Peter", "2026-06-01", Indirect("By Trust", 53_696))
        );

        count.Should().Be(new InsiderHoldingsCount(214_784, 214_784));
    }

    [Fact]
    public void Count_ADirectorReportsA13FFilersBlock_LeavesItOutButKeepsTheDirectorsOwn()
    {
        // Qorvo.
        var count = Count(
            Filing(
                "1362697",
                "Feld Peter A",
                "2026-08-12",
                Direct(12_500),
                Indirect("By Starboard Value LP(1)", 5_611_526)
            )
        );

        count.Shares.Should().Be(12_500);
    }

    [Fact]
    public void Count_ASplitFallsBetweenTwoReportsOfOneBlock_CountsItOnceOnTheLaterBasis()
    {
        var count = Count(
            [
                new StockSplit
                {
                    EffectiveDate = new DateOnly(2026, 6, 10),
                    Numerator = 10,
                    Denominator = 1,
                },
            ],
            Filing("10", "Acme Holdings LLC", "2026-06-01", Direct(1_000)),
            Filing("11", "Smith Jane", "2026-07-01", Indirect("By Acme Holdings, L.L.C.", 10_000))
        );

        count.Should().Be(new InsiderHoldingsCount(10_000, 10_000));
    }

    [Fact]
    public void Count_ANewerFilingLeavesAVehicleOut_KeepsItsBalance()
    {
        // InnSuites: the gift filing lists only the direct balance it changed.
        var count = Count(
            Filing("935419", "WIRTH JAMES F", "2026-06-01", Direct(1_001_000)),
            Filing("935419", "WIRTH JAMES F", "2026-08-31", Indirect("By Spouse", 7_983_386)),
            Filing("935419", "WIRTH JAMES F", "2026-09-01", Direct(1_000_000).Sold(1_000))
        );

        count.Shares.Should().Be(8_983_386);
    }

    [Theory]
    [InlineData("")]
    // The adviser's doubt covers the same shares, which are taken out once.
    [InlineData("Held in accounts managed by Starboard Value LP.")]
    public void Count_ANewerFilingLeavesOutASpouseWhoReportsToo_KeepsTheLineInDoubt(string note)
    {
        // Krystal Biotech: each spouse reported both balances, and the later filings drop the
        // "By Spouse" lines.
        var count = Count(
            Filing(
                    "1",
                    "Krishnan Suma",
                    "2026-02-27",
                    Direct(1_428_155),
                    Indirect("By Spouse", 1_500_253, "F1")
                )
                .With(notes: new() { ["F1"] = note }),
            Filing(
                "2",
                "Krishnan Krish S",
                "2026-02-27",
                Direct(1_500_253),
                Indirect("By Spouse", 1_428_155)
            ),
            Filing("2", "Krishnan Krish S", "2026-09-04", Direct(1_347_543).Sold(152_710)),
            Filing("1", "Krishnan Suma", "2026-09-04", Direct(1_302_145).Sold(126_010))
        );

        count.Should().Be(new InsiderHoldingsCount(5_578_096, 2_649_688));
    }

    [Fact]
    public void Count_AVehicleIsLaterFiledWithoutItsSpaces_IsTheSameVehicle()
    {
        // AtaiBeckley: the vehicle's whole block left under the run-together name.
        var count = Count(
            Filing(
                "1",
                "Angermayer Christian",
                "2026-04-10",
                Direct(0),
                Indirect("By Apeiron Investment Group Ltd.", 53_412_414)
            ),
            Filing(
                "1",
                "Angermayer Christian",
                "2026-09-14",
                Indirect("By ApeironInvestmentGroupLtd", 0).Sold(55_211_716)
            )
        );

        count.Shares.Should().Be(0);
    }

    [Fact]
    public void Count_ANewerFilingMovesAVehicleToAnotherName_CountsOnlyTheNewName()
    {
        // P.A.M. Transport: the trust is spelled another way and bought the other trust's shares.
        var count = Count(
            Filing(
                "1420867",
                "MOROUN MATTHEW T",
                "2026-05-12",
                Indirect("By Moroun Grantor Trust", 3_268_000),
                Indirect("By 2020 Lindsay Moroun Trust", 12_427_848)
            ),
            Filing(
                "1420867",
                "MOROUN MATTHEW T",
                "2026-09-08",
                Direct(0).Sold(3_268_000),
                Indirect("By Lindsay S. Moroun Trust", 15_695_848).Bought(3_268_000)
            )
        );

        count.Shares.Should().Be(15_695_848);
    }

    [Fact]
    public void Count_TheHoldersCoSignedSaleIsTheNewestReport_CountsNone()
    {
        // Nature's Sunshine: the parent files the subsidiary's sale of the whole block.
        var count = Count(
            Filing("2071437", "Fosun Pharma USA Inc.", "2025-06-06", Direct(2_854_607)),
            Filing(
                    "1557798",
                    "Shanghai Fosun Pharmaceutical (Group) Co., Ltd.",
                    "2025-06-30",
                    Indirect("by Fosun Pharma USA Inc.", 0).Sold(2_854_607)
                )
                .With(notes: [], signers: [("2071437", "Fosun Pharma USA Inc.")])
        );

        count.Shares.Should().Be(0);
    }

    [Fact]
    public void Count_OnePersonStopsReportingABlockItsHolderKeeps_StillCountsTheBlock()
    {
        // Rollins: one voting trust's interest in LOR ended; LOR sold nothing.
        var ended = Indirect("Held indirectly through LOR, Inc.", 0).Sold(145_284_066);
        ended.TransactionCode = TransactionCode.Other;
        var count = Count(
            Filing("1212243", "LOR INC", "2025-11-12", Direct(145_284_066)),
            Filing("84272", "Gary W. Rollins Voting Trust", "2026-09-17", ended)
        );

        count.Shares.Should().Be(145_284_066);
    }

    [Fact]
    public void Count_A13FFilerReportsABlockItsPartnersReportToo_LeavesItOutEverywhere()
    {
        // Bob's Discount Furniture: the sponsor's vehicle files no 13F, the sponsor does.
        var note = "Represents shares held by BCPE BDF Investor, LP.";
        var vehicle = ("2085166", "BCPE BDF Investor, LP");
        var count = Count(
            Filing(
                    "1517137",
                    "Starboard Value LP",
                    "2026-02-17",
                    Indirect("See Footnotes.", 95_370_751, "F1")
                )
                .With(notes: new() { ["F1"] = note }, signers: [vehicle]),
            Filing(
                    "2100847",
                    "Kilgallon John Thomas",
                    "2026-02-17",
                    Direct(1_000),
                    Indirect("See Footnotes.", 95_370_751, "F1")
                )
                .With(notes: new() { ["F1"] = note })
        );

        count.Shares.Should().Be(1_000);
    }

    [Fact]
    public void Count_ASharedVehicleOutsideTheReportingPersons_IsSuspectedNotMerged()
    {
        var count = Count(
            Filing("1", "Smith Jane", "2026-06-01", Indirect("By Smith Ventures LLC", 400_000)),
            Filing("2", "Smith Robert", "2026-07-01", Indirect("By: Smith Ventures, LLC", 300_000))
        );

        count.Should().Be(new InsiderHoldingsCount(700_000, 300_000));
    }

    [Fact]
    public void Count_PreferredSharesAndUnits_StayOutOfTheCommonTotal()
    {
        var count = Count(
            Filing(
                "1",
                "Smith Jane",
                "2026-06-01",
                Direct(23_527),
                Titled("Series C Depositary Shares", 2_000),
                Titled("7.00% Series A Preferred Stock", 3_000),
                Titled("Restricted Stock Units", 4_000),
                Titled("Special Voting Shares", 23_527)
            )
        );

        count.Shares.Should().Be(23_527);
    }

    [Fact]
    public void Count_AReportMayBeA13FFilersBlock_LeavesItOpen()
    {
        // Alkami: the sponsor's long list of signers needed a second filing, led by another of them.
        var count = Count(
            Filing(
                "1517137",
                "Starboard Value LP",
                "2026-05-14",
                Indirect("See footnote", 19_420_994).Sold(1_000)
            ),
            Filing(
                "1850009",
                "Starboard Genpar (Bermuda)",
                "2026-05-14",
                Indirect("See footnote", 19_420_994).Sold(1_000)
            )
        );

        count.Should().Be(new InsiderHoldingsCount(19_420_994, 0));
    }

    [Theory]
    // Yum China: two directors report the block of a fund that files nothing itself.
    [InlineData("The common stock is held directly by Pollos Investment L.P.", 12_035_635)]
    // Host Digital: two equal blocks, each of its own vehicle.
    [InlineData("These shares are held directly by 10X Master LLC.", 24_071_270)]
    public void Count_TwoNotesNameAHolderThatReportsNothing_AreSuspectedOnlyWhenItIsTheSame(
        string otherNote,
        long lowest
    )
    {
        var count = Count(
            Filing("1", "Hu Fred", "2026-06-01", Indirect("See Footnotes", 12_035_635, "F1"))
                .With(
                    notes: new()
                    {
                        ["F1"] = "The common stock is held directly by Pollos Investment L.P.",
                    }
                ),
            Filing(
                    "2",
                    "Yang William Wang",
                    "2026-06-01",
                    Indirect("See Footnotes", 12_035_635, "F1")
                )
                .With(notes: new() { ["F1"] = otherNote })
        );

        count.Should().Be(new InsiderHoldingsCount(24_071_270, lowest));
    }

    [Fact]
    public void Count_AJointFilingAssignsFourDirectBalances_CountsAllFour()
    {
        // Big Digital Energy, accession 0000912282-26-001310.
        var count = Count(
            Filing(
                    "2101945",
                    "Endeavor Blockchain, LLC",
                    "2026-09-28",
                    Noted(28_850, "F3"),
                    Noted(8_000, "F4"),
                    Noted(105_000, "F5"),
                    Noted(2_092_899, "F6")
                )
                .With(
                    notes: new()
                    {
                        ["F3"] =
                            "These shares are owned solely by PM Squared, LLC, which is a member of a group "
                            + "with Endeavor Blockchain, LLC.",
                        ["F4"] =
                            "These shares are owned solely by Joshua Kilgore, who is a member of a group "
                            + "with Endeavor Blockchain, LLC.",
                        ["F5"] =
                            "These shares are owned solely by Cody Smith, who is a member of a group with "
                            + "Endeavor Blockchain, LLC.",
                        ["F6"] =
                            "These shares are owned solely by Endeavor Blockchain, LLC. Joshua Kilgore is "
                            + "the sole member and manager of Endeavor Blockchain, LLC.",
                    },
                    signers:
                    [
                        ("1972752", "PM Squared LLC"),
                        ("2106415", "Smith Cody"),
                        ("2105932", "Kilgore Joshua Allen"),
                    ]
                )
        );

        count.Should().Be(new InsiderHoldingsCount(2_234_749, 2_234_749));
    }

    [Fact]
    public void Count_TwoSignersHoldEqualDirectBalances_CountsBoth()
    {
        // BeOne Medicines: each Baker brother holds 10,418 shares directly.
        var count = Count(
            Filing("1", "Baker Felix", "2026-06-11", Noted(10_418, "F14"), Noted(10_418, "F15"))
                .With(
                    notes: new()
                    {
                        ["F14"] = "Ordinary Shares held directly by Felix J. Baker.",
                        ["F15"] = "Ordinary Shares held directly by Julian C. Baker.",
                    },
                    signers: [("2", "Baker Julian")]
                )
        );

        count.Shares.Should().Be(20_836);
    }

    [Fact]
    public void Count_TradesOfTwoSignersInOneTable_FollowsEachOnesOwnBalance()
    {
        // St. Joe and Life Time: each row sells from another holder's block.
        var count = Count(
            Filing(
                    "1",
                    "Green LTF Holdings II LP",
                    "2026-05-05",
                    Noted(22_004_267, "F2").Sold(2_447_621),
                    Noted(20_846_918, "F2").Sold(1_157_349),
                    Noted(37_270, "F8").Sold(4_145),
                    Noted(35_310, "F8").Sold(1_960)
                )
                .With(
                    notes: new()
                    {
                        ["F2"] = "Represents shares of Common Stock held by Green LTF.",
                        ["F8"] = "Represents shares of Common Stock held by Associates VI-A.",
                    },
                    signers: [("2", "Green VI-A Holdings LLC")]
                )
        );

        count.Shares.Should().Be(20_882_228);
    }

    [Fact]
    public void Count_OneHoldersTwoClasses_AreTwoHoldings()
    {
        var count = Count(
            Filing("1", "Alpha Fund LP", "2026-06-01", Titled("Class A Common Stock", 5_000)),
            Filing(
                "2",
                "Smith Jane",
                "2026-06-01",
                IndirectOf("Class B Common Stock", "By Alpha Fund LP", 5_000)
            )
        );

        count.Should().Be(new InsiderHoldingsCount(10_000, 10_000));
    }

    [Fact]
    public void Count_TwoVehiclesPointAtAFootnote_TheOneALaterFilingLeavesOutStays()
    {
        // Dyne, accessions 0000950170-24-134961 and 0001193125-26-323754: both vehicles read "See
        // footnote", and the later filing reports only ForDyne.
        var count = Count(
            Filing(
                    "1823682",
                    "Kersten Dirk",
                    "2024-12-09",
                    Indirect("See footnote", 62_301, "F1"),
                    Indirect("See footnote", 5_400_545, "F2")
                )
                .With(
                    notes: new()
                    {
                        ["F1"] =
                            "The shares are held directly by FCF IV. Forbion Management, the director of FCF IV, may be deemed to have voting and dispositive power over the shares held by FCF IV.",
                        ["F2"] =
                            "The shares are held directly by ForDyne B.V. (\"ForDyne\"). ForDyne is jointly owned by Forbion Capital Fund IV Cooperatief U.A. (\"FCF IV\") and Forbion Growth Opportunities Fund II Cooperatief U.A.",
                    }
                ),
            Filing(
                    "1823682",
                    "Kersten Dirk",
                    "2026-07-27",
                    Indirect("See footnote", 3_586_796, "F2").Sold(261_460)
                )
                .With(
                    notes: new()
                    {
                        ["F2"] =
                            "The shares are held directly by ForDyne. ForDyne is jointly owned by Forbion Capital Fund IV Cooperatief U.A. (\"FCF IV\").",
                    }
                )
        );

        count.Shares.Should().Be(3_649_097);
    }

    [Theory]
    [InlineData("Held by the Smith 2012 Trust.", "Held by the Smith 2015 Trust.", 900_000)]
    [InlineData("Held by Alpha Fund.", "Held by Beta Fund, which Alpha Fund owns.", 900_000)]
    // Words both notes share after "held by" are no holder (ProFrac).
    [InlineData(
        "Held directly by FARJO Holdings. Each person disclaims shares held by or for others.",
        "Held directly by Wilks Brothers. Each person disclaims shares held by or for others.",
        900_000
    )]
    // The reference alone, with no note behind it.
    [InlineData("", "", 900_000)]
    // One holder under two short names (Celsius), and one plan in other words (Northwest Natural).
    [InlineData(
        "Mr. Milmoe manages CD Financial LLC (\"CDF\"). CDF is the record holder of the shares.",
        "Mr. Milmoe is the manager of CD Financial, LLC (\"CD\"). CD is the record holder of the shares.",
        400_000
    )]
    [InlineData(
        "Shares have been credited to the reporting person's account under the Company's Deferred Compensation Plan for Directors.",
        "Shares credited to reporting persons account under the Company's Deferred Compensation Plan for Directors and Executives.",
        400_000
    )]
    public void Count_ALaterRowPointsAtAFootnoteToo_FollowsTheEarlierOnlyOnTheNotesOwnWords(
        string earlier,
        string later,
        long expected
    ) =>
        Count(
            Filing("1", "Smith Jane", "2026-06-01", Indirect("See footnote", 500_000, "F1"))
                .With(notes: new() { ["F1"] = earlier }),
            Filing("1", "Smith Jane", "2026-07-01", Indirect("See footnote", 400_000, "F1"))
                .With(notes: new() { ["F1"] = later })
        )
            .Shares.Should()
            .Be(expected);

    [Fact]
    public void Count_ABalanceRunsOnUnderFootnotesThatNameNoHolder_IsOneHolding()
    {
        // Across filings (Nutex), and from one row to the next of a filing (Immunome).
        var count = Count(
            Filing("1", "Smith Jane", "2026-06-01", Indirect("See note 1", 500_000, "F1")),
            Filing(
                "1",
                "Smith Jane",
                "2026-07-01",
                Indirect("See note 1", 450_000, "F1").Sold(50_000),
                Indirect("See note 2", 420_000, "F2").Sold(30_000)
            )
        );

        count.Should().Be(new InsiderHoldingsCount(420_000, 420_000));
    }

    [Fact]
    public void Count_TheVehiclesNameIsRegisteredTwice_ProvesNoHolder()
    {
        var count = Count(
            Filing("1", "Alpha Fund LP", "2026-06-01", Direct(5_000)),
            Filing("2", "ALPHA FUND, L.P.", "2026-06-02", Direct(7_000)),
            Filing("3", "Smith Jane", "2026-06-03", Indirect("By Alpha Fund LP", 5_000))
        );

        count.Shares.Should().Be(17_000);
    }

    [Theory]
    // An unrelated person once held as many shares directly.
    [InlineData(500, 1_000)]
    // The same person's direct balance grew by 50 shares without a reason given.
    [InlineData(700, 1_050)]
    public void Count_AnOmittedTrustWithoutEvidenceOfContinuity_IsKept(
        long othersDirect,
        long laterDirect
    )
    {
        var later = Direct(laterDirect);
        var count = Count(
            Filing("1", "Smith Jane", "2026-01-05", Direct(1_000), Indirect("By Trust", 500)),
            Filing("2", "Jones Robert", "2026-01-05", Direct(othersDirect)),
            Filing("1", "Smith Jane", "2026-06-01", later),
            Filing("2", "Jones Robert", "2026-06-01", Direct(0).Sold(othersDirect))
        );

        count.Shares.Should().Be(laterDirect + 500);
        count
            .LowestShares.Should()
            .Be(laterDirect + 500 - (laterDirect - 1_000), "only the gain is in doubt");
    }

    [Fact]
    public void Count_AnOmittedClassIsConvertedIntoAnother_CountsOnlyTheNewClass()
    {
        // Aptera: 5,083,250 Class A shares came back as Class B.
        var converted = TitledIndirect("Class B Common Stock", 5_084_776).Bought(5_083_250);
        converted.TransactionCode = TransactionCode.Other;
        var count = Count(
            Filing(
                "1",
                "Johnson Michael Edious",
                "2025-09-30",
                TitledIndirect("Class A Common Stock", 5_083_250),
                TitledIndirect("Class B Common Stock", 1_526)
            ),
            Filing("1", "Johnson Michael Edious", "2026-01-07", converted)
        );

        count.Should().Be(new InsiderHoldingsCount(5_084_776, 5_084_776));

        static InsiderTransaction TitledIndirect(string title, long owned) =>
            IndirectOf(title, "By Michael Johnson Properties, Ltd.", owned);
    }

    [Fact]
    public void Count_PhantomStock_IsNoCommonStock()
    {
        // Methode, accession 0001599394-26-000011.
        var count = Count(
            Filing(
                "1599394",
                "Cadwallader Brian J",
                "2026-09-26",
                IndirectOf("Phantom Stock", "In Deferred Comp. Plan", 47_142),
                Indirect("In Trust", 6_800)
            )
        );

        count.Shares.Should().Be(6_800);
    }

    [Fact]
    public void Count_NotesNameOneOutsideVehicleAtTwoBalances_LeavesTheFloatOpen()
    {
        var count = Count(
            Filing("1", "Smith Jane", "2026-06-01", Indirect("See footnote", 400_000, "F1"))
                .With(notes: new() { ["F1"] = "Shares held by Smith Ventures, LLC." }),
            Filing("2", "Smith Robert", "2026-07-01", Indirect("See footnote", 300_000, "F1"))
                .With(notes: new() { ["F1"] = "Held directly by Smith Ventures LLC." })
        );

        count.Should().Be(new InsiderHoldingsCount(700_000, 300_000));
        count.LeavesFloatOpen(1_000_000).Should().BeTrue();
    }

    [Fact]
    public void Count_A13FFilerCoSignsWithoutLeading_CountsTheBlockButLeavesItOpen()
    {
        // Sinda, accession 0001193125-26-283082: the adviser signs; its own 13F may hold the block.
        var count = Count(
            Filing(
                    "1564994",
                    "ELECTRUM GLOBAL HOLDINGS L.P.",
                    "2026-06-25",
                    Direct(110_435_087),
                    Indirect("By Spouse", 1_000)
                )
                .With(notes: [], signers: [("1517137", "Starboard Value LP")])
        );

        count.Should().Be(new InsiderHoldingsCount(110_436_087, 1_000));
    }

    [Fact]
    public void Count_A13FFilerCoSignsAPersonsOwnShares_KeepsThemCertain()
    {
        var count = Count(
            Filing("1", "Singer Eric", "2026-09-11", Noted(112_001, "F5"))
                .With(
                    notes: new() { ["F5"] = "Securities held directly by Mr. Eric Singer." },
                    signers: [("1517137", "Starboard Value LP")]
                )
        );

        count.Should().Be(new InsiderHoldingsCount(112_001, 112_001));
    }

    [Fact]
    public void Count_ALineHeldThroughAnEntityByATrust_IsRestatedByTheEntitysName()
    {
        // HCA: the family's stakes in Hercules were filed apart in 2025 and as one block in 2026.
        var count = Count(
            Filing(
                "1",
                "Frist William R",
                "2025-04-29",
                Indirect("Held indirectly through Hercules Holding II by Frisco, Inc.", 7_072_827)
            ),
            Filing("1392780", "HERCULES HOLDING II", "2026-02-10", Direct(32_282_889)),
            Filing(
                "1",
                "Frist William R",
                "2026-04-28",
                Indirect("By Hercules Holding II", 32_282_889)
            )
        );

        count.Should().Be(new InsiderHoldingsCount(32_282_889, 32_282_889));
    }

    [Fact]
    public void Count_OneSecuritySpelledTwoWaysInAFiling_IsOneBalance()
    {
        // Z Squared, accession 0001683168-26-001029.
        var count = Count(
            Filing(
                "1846623",
                "Mehalick David",
                "2026-02-13",
                Titled("Common stock", 330_192),
                Titled("Common Stock", 330_192)
            )
        );

        count.Shares.Should().Be(330_192);
    }

    [Theory]
    // 99 or 95 held of 100 shares: a float of one or of five.
    [InlineData(99, 95, 100, true)]
    [InlineData(204, 200, 1_000, false)]
    [InlineData(100, 100, 100, false)]
    public void LeavesFloatOpen_IsMeasuredOnTheSmallestFloat(
        long shares,
        long lowest,
        long outstanding,
        bool open
    ) => new InsiderHoldingsCount(shares, lowest).LeavesFloatOpen(outstanding).Should().Be(open);

    private static string HourLoopNote(string spouse) =>
        $"Represents shares owned by {spouse} spouse. Together, Mr. Lai and Ms. Yu beneficially own "
        + "33,363,314 shares of the issuer's common stock.";

    private static InsiderHoldingsCount Count(params TestFiling[] filings) => Count([], filings);

    private static InsiderHoldingsCount Count(
        List<StockSplit> splits,
        params TestFiling[] filings
    ) =>
        InsiderHoldings.Count(
            filings.Select((filing, index) => filing.Build(index)).ToList(),
            new InsiderHoldingsIssuer("Issuer Corp", new HashSet<string> { "999" }),
            InsiderHolderDirectory.OfInstitutions([("1517137", "Starboard Value LP")]),
            new HashSet<string> { "1517137" },
            splits
        );

    private static TestFiling Filing(
        string cik,
        string name,
        string filed,
        params InsiderTransaction[] rows
    ) => new(cik, name, DateOnly.Parse(filed), rows);

    private static InsiderTransaction Titled(string title, long owned) =>
        new()
        {
            SecurityTitle = title,
            SharesOwnedAfter = owned,
            Shares = owned,
            TransactionCode = TransactionCode.Holding,
            OwnershipNature = OwnershipNature.Direct,
        };

    private static InsiderTransaction Direct(long owned) => Titled(Common, owned);

    private static InsiderTransaction Noted(long owned, string note)
    {
        var row = Direct(owned);
        row.OwnershipNatureFootnoteIds = [note];
        return row;
    }

    private static InsiderTransaction Indirect(string nature, long owned, params string[] notes) =>
        IndirectOf(Common, nature, owned, notes);

    private static InsiderTransaction IndirectOf(
        string title,
        string nature,
        long owned,
        params string[] notes
    )
    {
        var row = Titled(title, owned);
        row.OwnershipNature = OwnershipNature.Indirect;
        row.NatureOfOwnership = nature;
        row.OwnershipNatureFootnoteIds = [.. notes];
        return row;
    }
}
