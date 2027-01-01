using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

public class CusipClassKeyTests
{
    private const string Cusip = "000001100";

    public static TheoryData<string, string> ClassBTitles
    {
        get
        {
            string[] filed =
            [
                "CL B",
                "CL B NON VTG",
                "CLASS B NON-VOTING",
                "CL B NON-VOTING",
                "CLASS B FOUNDER",
                "CL B FOUNDERS SHS",
            ];
            string[] registered =
            [
                "Class B Common Stock",
                "Class B Non-Voting Common Stock",
                "Non-Voting Class B Common Stock",
                "Class B Nonvoting Common Stock, $0.01 par value",
                "Class B Founder Shares",
                "Class B Founder's Common Stock",
            ];
            var pairs = new TheoryData<string, string>();
            foreach (var one in filed)
            foreach (var other in registered)
                pairs.Add(one, other);
            return pairs;
        }
    }

    // The stored text is compared in the database, so its spelling can never change.
    [Theory]
    [InlineData("Common Stock, $0.01 par value", "CommonShares||share")]
    [InlineData("Class A Common Stock", "CommonShares|A|share")]
    [InlineData("Common Stock, Series c", "CommonShares|C|share")]
    [InlineData("Class A-12 Common Stock", "CommonShares|A-12|share")]
    [InlineData("Class AA Common Stock", "CommonShares|AA|share")]
    [InlineData("Class II Common Stock", "CommonShares|II|share")]
    [InlineData("Class A Subordinate Voting Shares", "CommonShares|A|share")]
    [InlineData(
        "Common Stock and associated preferred stock purchase rights",
        "CommonShares||share"
    )]
    // Nobody can tell which class these are, or that they have none.
    [InlineData("Common Stock and Series A Preferred Stock Purchase Rights", null)]
    [InlineData("Class A and Class B Common Stock", null)]
    [InlineData("Class A and B Common Stock", null)]
    [InlineData("Class A/B Common Stock", null)]
    [InlineData("Class A\u201112 Common Stock", "CommonShares|A-12|share")]
    [InlineData("CL A Common Stock", "CommonShares|A|share")]
    [InlineData("Classes I and II Common Stock", null)]
    [InlineData("Class A, B and C Common Stock", null)]
    [InlineData("Class A Common Stock and B Common Stock", null)]
    [InlineData("Class \"A\" Common Stock", null)]
    [InlineData("Common Stock of any class", null)]
    [InlineData("Non-Voting Common Stock", null)]
    [InlineData("Subordinate Voting Shares", null)]
    [InlineData("Global Depositary Shares", null)]
    public void Of_RegisteredTitle_KeepsTheWholeClassOrNothing(string title, string expected)
    {
        var key = CusipClassKey.Of(Registered(title));

        key.Should().Be(expected);
        CusipClassKey.TryRead(key, out var read).Should().Be(expected != null);
        read?.ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData("Class A Common Stock", "A")]
    [InlineData("shares of Series A common stock, par value $0.01 per share", "A")]
    [InlineData("Class A-12 Common Stock", "A-12")]
    [InlineData("Class II Common Stock", "II")]
    [InlineData("Class\u00a0A Common Stock", "A")]
    [InlineData("Common Stock", "")]
    [InlineData("Class A Common Stock and Class B Common Stock", null)]
    [InlineData("Classes A and B Common Stock", null)]
    [InlineData("Class A/B Common Stock", null)]
    [InlineData("Class Alpha Common Stock", null)]
    [InlineData("Non-Voting Common Stock", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("Classes I and II Common Stock", null)]
    [InlineData("Class A\u201112 Common Stock", "A-12")]
    [InlineData("CL A Common Stock", "A")]
    [InlineData("Class A\u201312 Common Stock", "A-12")]
    [InlineData("Class A\u221212 Common", "A-12")]
    [InlineData("Class A - 12 Common Stock", null)]
    [InlineData("Class A- 12 Common", null)]
    [InlineData("Class A -12 Common", null)]
    [InlineData("Class A--12 Common", null)]
    [InlineData("Class A - Common Stock", "A")]
    [InlineData("Class I and II Common Stock", null)]
    [InlineData("Class I or Class II Common Stock", null)]
    [InlineData("Series I through V Common", null)]
    [InlineData("Class A, B and C Common Stock", null)]
    [InlineData("Class A.1 Common Stock", null)]
    [InlineData("Class A and B-1 Common", null)]
    [InlineData("Class A & B Common", null)]
    [InlineData("Class A Common Stock and B Common Stock", null)]
    [InlineData("CLA-12 COM", "A-12")]
    [InlineData("COM CL A\u201112", "A-12")]
    [InlineData("COM CL A-12", "A-12")]
    [InlineData("COM CLA", "A")]
    [InlineData("COM CL. A", "A")]
    [InlineData("COM CL II", "II")]
    [InlineData("COM CLII", "II")]
    [InlineData("COM CLS A B", null)]
    [InlineData("CLS A COM", null)]
    [InlineData("SER A&B COM", null)]
    [InlineData("COM -A-", null)]
    [InlineData("SHS A", null)]
    [InlineData("A SHS", null)]
    [InlineData("COM SER C SIRIU", null)]
    [InlineData("CL A NEW", "A")]
    [InlineData("CL A ORD", "A")]
    [InlineData("SHS CLASS A", "A")]
    [InlineData("CLASS A COM", "A")]
    [InlineData("COM", "")]
    [InlineData("COM NEW", "")]
    [InlineData("SPONSORED ADS", "")]
    [InlineData("ORD SHS", "")]
    [InlineData("SHS BEN INT", "")]
    [InlineData("COM NON VTG", null)]
    [InlineData("Class \u2161 Common Stock", "II")]
    [InlineData("Class\u200b A Common Stock", "A")]
    [InlineData("Class \u0410 Common Stock", null)]
    [InlineData("Class\u0410 Common Stock", null)]
    [InlineData("Class_A Common Stock", "A")]
    [InlineData("ClassA Common Stock", "A")]
    [InlineData("Class-A Common Stock", null)]
    [InlineData("Common Stock, $0.01 par value", "")]
    [InlineData("Common Stock, par value U.S. $0.01 per share", "")]
    [InlineData("Class A Common Stock (A Shares)", "A")]
    [InlineData("Class A Common Stock, par value $.01 per share", "A")]
    [InlineData("Common Stock, Series c", "C")]
    [InlineData("Class AA Common Stock", "AA")]
    [InlineData("Class A Subordinate Voting Shares", "A")]
    [InlineData("Common Stock and associated preferred stock purchase rights", "")]
    [InlineData("Common Stock and Series A Preferred Stock Purchase Rights", null)]
    [InlineData("Class A and Class B Common Stock", null)]
    [InlineData("Class A and B Common Stock", null)]
    [InlineData("Class \"A\" Common Stock", null)]
    [InlineData("Common Stock of any class", null)]
    [InlineData("Subordinate Voting Shares", null)]
    [InlineData("Common units representing limited partner interests", "")]
    [InlineData("American Depositary Shares, each representing one Class A share", "A")]
    [InlineData("Common Shares of Beneficial Interest", "")]
    [InlineData("Founder's Common Stock", null)]
    [InlineData("Moody's Common Stock", null)]
    [InlineData("a share of Common Stock", "")]
    [InlineData("Common Stock of Service Class Co", null)]
    [InlineData("Clean Series Common", null)]
    [InlineData("Ordinary Shares, nominal value EUR 0.16", "")]
    [InlineData("Ordinary Shares A", null)]
    [InlineData("Common Stock II", null)]
    [InlineData("Class 1 Common Stock", "1")]
    [InlineData("Class A Common Stock, Series 1", null)]
    [InlineData("Class A\ufe6312 Common", "A-12")]
    [InlineData("Class A\u00ad12 Common", null)]
    public void DesignatorOfTitle_TellsNoneFromUnreadAndNeverShortens(
        string title,
        string expected
    ) => CusipClassKey.DesignatorOfTitle(title).Should().Be(expected);

    [Fact]
    public void DesignatorOfTitle_BrokenText_IsUnread()
    {
        var broken = "Class A Common Stock " + '\ud800';

        CusipClassKey.DesignatorOfTitle(broken).Should().BeNull();
        CusipClassKey.IsReceiptTitle(broken).Should().BeNull();
    }

    // Siblings share a letter and only their names differ, so a word nobody can explain is no class.
    [Theory]
    [InlineData("Series A North Group Common Stock", null)]
    [InlineData("Series A South Group Common Stock", null)]
    [InlineData("North Group Series A Common Stock", null)]
    [InlineData("North Series A Common Stock", null)]
    [InlineData("Series A Common Stock, North Group", null)]
    [InlineData("COM SER A NORTH", null)]
    [InlineData("COM NORTH SER A", null)]
    [InlineData("Class A Tracking Stock", null)]
    [InlineData("Series A Tracking Stock", null)]
    [InlineData("Common Stock 1", null)]
    [InlineData("COM 1", null)]
    [InlineData("Common Stock No. 1", null)]
    [InlineData("COM NEW 2022", null)]
    [InlineData("Class 1 Common Stock", "1")]
    [InlineData("Class 1 Common Stock, par value $0.01", "1")]
    [InlineData("COM CL 1 PAR .01", "1")]
    [InlineData("Class A Common Stock 1", null)]
    [InlineData("Class A Common Stock One", null)]
    [InlineData("COM NEW", "")]
    [InlineData("CL A", "A")]
    [InlineData("CL A SUB VTG", "A")]
    [InlineData("CL B SUB VTG SHS", "B")]
    [InlineData("CL A EXCH LT VTG", "A")]
    [InlineData("Class A Exchangeable Limited Voting Shares", "A")]
    [InlineData("Exchangeable Shares", null)]
    [InlineData("Class A Subordinate Voting Shares", "A")]
    [InlineData("Class A Non-Voting Common Stock", "A")]
    [InlineData("Class F Founder Shares", "F")]
    [InlineData("Sub-share Certificates of Proprietary Interest", "")]
    [InlineData("Sub-share Certificates of Proprietary Interest, par value $0.03-1/3 each", null)]
    [InlineData("Common units representing limited partner interests", "")]
    [InlineData("Class A Common Units Representing Limited Partner Interests", "A")]
    [InlineData("UNIT LTD PARTN", "")]
    [InlineData("COM UNIT RP LP", "")]
    [InlineData("COM SHS BEN INT", "")]
    [InlineData("Trust Units", "")]
    [InlineData("COM PAR $0.01", "")]
    [InlineData("COM PAR .01", "")]
    [InlineData("COM $.01 PAR", "")]
    [InlineData("COM PAR", "")]
    [InlineData("COM NPV", "")]
    [InlineData("COM NO PAR", "")]
    [InlineData("COM USD0.01", null)]
    [InlineData("COM STATED $5", "")]
    [InlineData("Common Stock, stated value $1.00 per share", "")]
    [InlineData("Common Shares, nominal value CHF 0.02 per share", "")]
    [InlineData("Ordinary Shares, nominal value of $0.01 per share", "")]
    [InlineData("Ordinary Shares of \u00a30.01 each", "")]
    [InlineData("Ordinary Shares, par value HK$0.10", "")]
    [InlineData("Ordinary Shares, US$0.0001 par value per share", "")]
    [InlineData("Common Stock $2", null)]
    [InlineData("Common Stock, 2 par value", null)]
    [InlineData("Common Stock, without par value", "")]
    [InlineData("Ordinary Shares, NIS 0.01 par value per share", "")]
    [InlineData("Common Stock, $1-2/3 par value", null)]
    [InlineData(
        "American Depositary Shares, each representing 13 Ordinary Shares, par value $0.0001 per share",
        ""
    )]
    [InlineData(
        "American Depositary Shares, each representing one half of an Ordinary Share of 25\u00a2 each",
        ""
    )]
    [InlineData(
        "American Depositary Shares (as evidenced by American Depositary Receipts), each representing one ordinary share",
        ""
    )]
    [InlineData(
        "American Depositary Share representing 100 Series B Shares, par value 50 Rupiah per share",
        "B"
    )]
    [InlineData("American Depositary Shares, each representing two Class A ordinary shares", "A")]
    [InlineData("SPONSORED ADR", "")]
    [InlineData("SPON ADR NEW", "")]
    [InlineData("Units, each representing 5 common shares", null)]
    [InlineData("Common Stock, $0.01 par value including the Preferred Stock Purchase Rights", "")]
    [InlineData(
        "Common Stock, par value $0.01 per share (and associated Preferred Share Purchase Rights)",
        ""
    )]
    [InlineData(
        "Common Stock, par value $0.01 per share, together with the associated Preferred Stock Purchase Rights",
        ""
    )]
    [InlineData("Common Stock and Rights", null)]
    [InlineData("Common Stock and Warrants", null)]
    [InlineData("Rights to purchase Common Shares, no par value", null)]
    [InlineData("Class A Shares (and associated Preferred Share Purchase Rights)", null)]
    [InlineData("Common Stock and North Group Purchase Rights", null)]
    [InlineData("COM A $0.01 PAR", null)]
    [InlineData("COM PAR $1 A SHS", null)]
    [InlineData("CL A $0.01 PAR", "A")]
    [InlineData("Class A $0.0001 par value", "A")]
    [InlineData("COM A$.01 PAR", null)]
    [InlineData("COM SER 1 $0.01 PAR", "1")]
    [InlineData("COM B PAR .01", null)]
    [InlineData("COM PAR .01 B", null)]
    [InlineData("COM PAR VALUE", "")]
    [InlineData("COM 1 PAR", null)]
    [InlineData("Series A Global Common Stock", null)]
    [InlineData("Series A American Common Stock", null)]
    [InlineData("Class A Value Common Stock", null)]
    [InlineData("Global Depositary Shares", "")]
    [InlineData("Common Stock, 5p par value", "")]
    [InlineData("Common Stock no par, Class A and associated rights", null)]
    [InlineData("CL A PAR $.01 B", null)]
    [InlineData("COM CL A PAR 0.0001", "A")]
    [InlineData("Class A Common Stock, par value $1, and B", null)]
    [InlineData("Common Stock (and associated rights), par value $0.01 per share", "")]
    [InlineData("Common Stock (no par)", "")]
    [InlineData("COM PAR $", "")]
    [InlineData("SHS A", null)]
    [InlineData("com a", null)]
    [InlineData("ordinary shares a", null)]
    [InlineData("a share of Common Stock", "")]
    [InlineData("Capital Stock", "")]
    [InlineData("EQUITY", "")]
    [InlineData("Betnet Holdings Capital Stock", null)]
    [InlineData("REIT", null)]
    [InlineData("NEW", null)]
    [InlineData("SIRI", null)]
    [InlineData("USD CL A SHS", null)]
    [InlineData("Common Stock of North", null)]
    [InlineData("Common/Ordinary", "")]
    [InlineData("Ordinary Shares - New", "")]
    public void DesignatorOfTitle_EveryOtherWordHasToBeGeneric(string title, string expected) =>
        CusipClassKey.DesignatorOfTitle(title).Should().Be(expected);

    // The letter alone, however many write it, does not outweigh those that name the group.
    [Theory]
    [InlineData(50, 45, 5, "CommonShares|A|share")]
    [InlineData(50, 44, 6, null)]
    [InlineData(90, 0, 10, "CommonShares|A|share")]
    [InlineData(89, 0, 11, null)]
    [InlineData(0, 90, 10, "CommonShares||share")]
    [InlineData(0, 89, 11, null)]
    public void Of_SomeFilersNameTheGroup_IsReadOnlyWhileTheyAreNoise(
        int lettered,
        int plain,
        int grouped,
        string expected
    ) =>
        CusipClassKey
            .Of(Filed(("COM SER A", lettered), ("COM", plain), ("COM SER A NORTH", grouped)))
            .Should()
            .Be(expected);

    [Fact]
    public void Of_TwoGroupsOfOneSeries_NeverShareAKey()
    {
        CusipClassKey.Of(Registered("Series A North Group Common Stock")).Should().BeNull();
        CusipClassKey.Of(Registered("Series A South Group Common Stock")).Should().BeNull();
        CusipClassKey.Of(Filed(("COM SER A NORTH", 20))).Should().BeNull();
        CusipClassKey.TryReadCommonShareClass(null, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("Common Stock", false)]
    [InlineData("Ordinary Shares", false)]
    [InlineData("American Depositary Shares, each representing one Ordinary Share", true)]
    [InlineData("American Depository Receipts", true)]
    [InlineData("Ordinary Shares (represented by ADSs)", true)]
    [InlineData("American Depositary\u200b\u00a0Shares", true)]
    [InlineData("Global Depositary Receipts", null)]
    [InlineData("Depositary Shares, each representing one share of Common Stock", null)]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void IsReceiptTitle_OnlyFalseRulesAReceiptOut(string title, bool? expected) =>
        CusipClassKey.IsReceiptTitle(title).Should().Be(expected);

    [Fact]
    public void Of_DepositaryReceipt_IsNotTheShareItStandsFor()
    {
        const string title = "American Depositary Shares, each representing one Class A share";

        CusipClassKey
            .Of(Registered(title, isAmericanDepositary: true))
            .Should()
            .Be("CommonShares|A|receipt");
    }

    [Theory]
    [InlineData("COM", "Common Stock")]
    [InlineData("COM CL A", "Class A Common Stock")]
    [InlineData("SHS CLASS A", "Class A Ordinary Shares")]
    public void Of_ClassReadByFilersAndThenRegistered_StaysTheSame(string filed, string title)
    {
        var filers = Filed((filed, 20));
        filers.Source.Should().Be(CusipClassSource.Filers);
        var registered = Registered(title);
        registered.Source.Should().Be(CusipClassSource.Registration);

        CusipClassKey.Of(filers).Should().NotBeNull().And.Be(CusipClassKey.Of(registered));
    }

    // A letter names the class whole: what else a title says of its votes or its holders is the same share.
    [Theory]
    [MemberData(nameof(ClassBTitles))]
    public void Of_OneLetterWithAndWithoutItsModifier_IsOneClassWhoeverStatesIt(
        string filed,
        string title
    )
    {
        var filers = Filed((filed, 20));
        var registered = Registered(title);

        (filers.Source, registered.Source)
            .Should()
            .Be((CusipClassSource.Filers, CusipClassSource.Registration));
        CusipClassKey.Of(filers).Should().Be("CommonShares|B|share");
        CusipClassKey.Of(registered).Should().Be("CommonShares|B|share");
    }

    [Fact]
    public void Of_FilersMixTheModifierAndTheLetterAlone_IsOneClass() =>
        CusipClassKey
            .Of(Filed(("CL B", 8), ("CL B NON VTG", 7), ("CLASS B FOUNDER", 5)))
            .Should()
            .Be("CommonShares|B|share");

    [Theory]
    [InlineData("CL A NON VTG", "Class A Non-Voting Common Stock", "CommonShares|A|share")]
    [InlineData("CL B-12 NON VTG", "Class B-12 Non-Voting Common Stock", "CommonShares|B-12|share")]
    [InlineData("SPON ADS CL B", "American Depositary Shares, Class B", "CommonShares|B|receipt")]
    [InlineData("COM NON VTG", "Non-Voting Common Stock", null)]
    [InlineData("COM FOUNDER", "Founder Shares", null)]
    [InlineData("CL A&B NON VTG", "Class A and Class B Non-Voting Common Stock", null)]
    [InlineData("CL B TRACKING", "Class B Tracking Stock", null)]
    [InlineData("CL B NON VTG NTH", "Class B Non-Voting North Group Common Stock", null)]
    public void Of_AnotherShareBesideTheModifier_IsNeverPlainClassB(
        string filed,
        string title,
        string expected
    )
    {
        var isReceipt = title.StartsWith("American", StringComparison.Ordinal);

        CusipClassKey.Of(Filed((filed, 20))).Should().Be(expected);
        CusipClassKey.Of(Registered(title, isReceipt)).Should().Be(expected);
    }

    [Theory]
    [InlineData("COM", 18, "COM CL A", 2, "CommonShares||share")]
    [InlineData("COM", 17, "COM CL A", 3, null)]
    [InlineData("COM", 10, "COM CL A", 10, "CommonShares|A|share")]
    [InlineData("COM CL B", 10, "COM CL A", 10, null)]
    [InlineData("COM CL AA", 20, "COM", 1, "CommonShares|AA|share")]
    [InlineData("COM NON VTG", 20, "COM", 1, null)]
    [InlineData("COM CL A\u201112", 20, "COM CL A-12", 5, "CommonShares|A-12|share")]
    [InlineData("COM CL II", 20, "COM", 1, "CommonShares|II|share")]
    [InlineData("COM -A-", 20, "COM", 1, null)]
    [InlineData("COM CL A&B", 20, "COM", 1, null)]
    [InlineData("SPONSORED ADS", 20, "COM", 1, "CommonShares||receipt")]
    [InlineData("SPONSORED ADS", 10, "COM", 10, null)]
    public void Of_FilersAlone_NeedsThemToAgree(
        string one,
        int holders,
        string other,
        int otherHolders,
        string expected
    ) => CusipClassKey.Of(Filed((one, holders), (other, otherHolders))).Should().Be(expected);

    [Theory]
    [InlineData("Common Stock", "Common Stock, par value $0.01", "CommonShares||share")]
    [InlineData("Class A Common Stock", "Class A Common Stock", "CommonShares|A|share")]
    [InlineData("Class A Common Stock", "Common Stock", null)]
    [InlineData("Ordinary Shares", "Ordinary Shares", null)]
    [InlineData("American Depositary Shares", "Ordinary Shares", null)]
    [InlineData(
        "American Depositary Shares",
        "American Depositary Shares",
        "CommonShares||receipt"
    )]
    public void Of_OwnershipFilersAlone_NeverTakesAnUnstatedClassForNone(
        string one,
        string other,
        string expected
    )
    {
        var evidence = new CusipHandoverScenario("MAIN", null).Evidence();
        OwnershipClassTitle[] titles =
        [
            new("1", one, ListedSecurityType.CommonShares),
            new("2", other, ListedSecurityType.CommonShares),
        ];

        var reading = CusipClassReading.ReadUnrecorded(evidence, Cusip, "OLD", titles);

        reading.Source.Should().Be(CusipClassSource.OwnershipFilings);
        CusipClassKey.Of(reading).Should().Be(expected);
    }

    // The title is registered for the symbol, which the successor has now. Filers who named the number
    // itself say which class that was, or that it was a receipt.
    [Theory]
    [InlineData("Class A Common Stock", "Class B Common Stock", "Class B Common Stock", null)]
    [InlineData("Common Stock", "Class B Common Stock", "Class B Common Stock", null)]
    [InlineData("Class A Common Stock", "Class B Common Stock", "Common Stock", null)]
    [InlineData("Class A Common Stock", "Class A Common Stock", "Class B Common Stock", null)]
    [InlineData("Class A Common Stock", "Series B North Group Common Stock", "Common Stock", null)]
    [InlineData(
        "Ordinary Shares",
        "American Depositary Shares",
        "American Depositary Shares",
        null
    )]
    // Many leave the class out, or name the ordinary share behind a receipt, which denies nothing.
    [InlineData("Class A Common Stock", "Common Stock", "Common Stock", "CommonShares|A|share")]
    [InlineData(
        "Class A Common Stock",
        "Class A Common Stock",
        "Common Stock",
        "CommonShares|A|share"
    )]
    [InlineData("Common Stock", "Common Stock", "Common Stock", "CommonShares||share")]
    public void Of_RegisteredTitleAndOwnershipFilers_HoldsOnlyAClassNobodyContradicts(
        string registered,
        string one,
        string other,
        string expected
    )
    {
        var reading = Unrecorded(registered, one, other);

        CusipClassKey.Of(reading).Should().Be(expected);
        // What the verdicts read of it stays.
        reading.Source.Should().Be(CusipClassSource.Registration);
        reading.IsCommon.Should().BeTrue();
    }

    [Fact]
    public void Of_OneFilerOfManyMisnamesTheClass_KeepsTheRegisteredOne() =>
        CusipClassKey
            .Of(
                Unrecorded(
                    "Class A Common Stock",
                    "Class A Common Stock",
                    "Class A Common Stock",
                    "Class B Common Stock"
                )
            )
            .Should()
            .Be("CommonShares|A|share");

    private static CusipClassReading Unrecorded(string registered, params string[] owned) =>
        CusipClassReading.ReadUnrecorded(
            Evidence(registered),
            Cusip,
            "CO",
            owned.Select(
                (title, filer) =>
                    new OwnershipClassTitle($"{filer}", title, ListedSecurityType.CommonShares)
            )
        );

    [Fact]
    public void Of_UnreadOrDisputed_IsNull()
    {
        var known = Registered("Common Stock");

        CusipClassKey.Of(null).Should().BeNull();
        CusipClassKey.Of(known with { Kind = ListedSecurityType.Unknown }).Should().BeNull();
        CusipClassKey.Of(known with { Disputed = true }).Should().BeNull();
        CusipClassKey.Of(known with { Designator = null }).Should().BeNull();
        CusipClassKey.Of(known with { IsDepositary = null }).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("common (12b)")]
    [InlineData("CommonShares")]
    [InlineData("CommonShares|A")]
    [InlineData("CommonShares|A|share|")]
    [InlineData("CommonShares|a|share")]
    [InlineData("CommonShares|A |share")]
    [InlineData("CommonShares|OF|share")]
    [InlineData("CommonShares|A|other")]
    [InlineData("commonshares|A|share")]
    [InlineData("1|A|share")]
    [InlineData("99|A|share")]
    [InlineData("Unknown||share")]
    [InlineData("Other||share")]
    public void TryRead_AnythingOfDoesNotWrite_IsRefused(string key)
    {
        CusipClassKey.TryRead(key, out var read).Should().BeFalse();
        read.Should().BeNull();
        CusipClassKey.TryReadCommonShareClass(key, out var designator).Should().BeFalse();
        designator.Should().BeNull();
    }

    [Theory]
    [InlineData("CommonShares||share", true, "")]
    [InlineData("CommonShares|A|share", true, "A")]
    [InlineData("CommonShares|A-12|share", true, "A-12")]
    [InlineData("CommonShares||receipt", false, null)]
    [InlineData("PreferredShares|A|share", false, null)]
    public void TryReadCommonShareClass_KnownClass_IsGivenForCommonSharesAlone(
        string key,
        bool expected,
        string designator
    )
    {
        CusipClassKey.TryRead(key, out _).Should().BeTrue();
        CusipClassKey.TryReadCommonShareClass(key, out var read).Should().Be(expected);
        read.Should().Be(designator);
    }

    private static CusipClassReading Registered(string title, bool isAmericanDepositary = false) =>
        CusipClassReading.OfSymbol(Evidence(title, isAmericanDepositary), "CO");

    private static CusipHandoverEvidence Evidence(
        string title,
        bool isAmericanDepositary = false
    ) =>
        new()
        {
            IssuerId = Guid.NewGuid(),
            MainTicker = "CO",
            Archive = new CusipSpanArchive([]),
            Registrations = new Dictionary<string, RegisteredSecurity>
            {
                ["CO"] = new(
                    "CO",
                    title,
                    ListedSecurityType.CommonShares,
                    isAmericanDepositary,
                    "1"
                ),
            },
        };

    private static CusipClassReading Filed(params (string Title, int Holders)[] titles) =>
        CusipClassReading.Read(
            new CusipHandoverScenario("MAIN", null).Titled(Cusip, titles).Evidence(),
            Cusip
        );
}
