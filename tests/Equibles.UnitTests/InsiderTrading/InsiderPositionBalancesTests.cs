using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Sec.Models;

namespace Equibles.UnitTests.InsiderTrading;

// Record-replay of real Forms 4: each balance a filing reports must count once. A vehicle traded
// several times must not be summed with its own intermediate balances, even when a one-off
// footnote marks one of the trades, and separate vehicles must each count.
public class InsiderPositionBalancesTests
{
    private static List<InsiderTransaction> Parse(string asset)
    {
        var xml = File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "InsiderTrading", asset)
        );
        var root = InsiderFilingParser.TryGetOwnershipRoot(xml);
        var period = DateOnly.Parse(root.Element("periodOfReport")!.Value);
        var rows = InsiderFilingParser.ParseTransactions(
            root,
            new InsiderOwner { OwnerCik = "1", Name = "Owner" },
            Guid.NewGuid(),
            new FilingData
            {
                AccessionNumber = "0000000000-26-000001",
                Form = "4",
                FilingDate = period.AddDays(2),
                ReportDate = period,
            },
            false
        );
        return rows.Where(row => row.SecurityKind == InsiderSecurityKind.NonDerivative).ToList();
    }

    private static List<long> Indirect(List<InsiderTransaction> rows) =>
        InsiderPositionBalances
            .Resolve(rows)
            .Rows.Where(row => row.OwnershipNature == OwnershipNature.Indirect)
            .Select(row => row.SharesOwnedAfter)
            .Order()
            .ToList();

    [Fact]
    public void Resolve_NvidiaCeo_CountsEveryNamedVehicle()
    {
        // Accession 0001197649-26-000012: a gift by his trust and nine holding lines, two of them
        // with equal balances under different names.
        var rows = Parse("form4-nvidia-ceo-vehicles.xml");

        var closings = InsiderPositionBalances.Resolve(rows);

        closings.IndirectAmbiguous.Should().BeFalse();
        Indirect(rows).Sum().Should().Be(741_420_494);
        closings
            .Rows.Single(row => row.OwnershipNature == OwnershipNature.Direct)
            .SharesOwnedAfter.Should()
            .Be(70_100_666);
    }

    [Fact]
    public void Resolve_SonidaFundsWithOneOffFootnotes_ChainEachFundsTrades()
    {
        // Accession 0000895345-26-000353: two funds each dispose of shares and then exercise; every
        // line reads "See footnotes" and the first trade of each carries an extra footnote.
        var rows = Parse("form4-sonida-chained-see-footnotes.xml");

        Indirect(rows).Should().Equal(807_115, 6_857_823);
        InsiderPositionBalances.Resolve(rows).IndirectAmbiguous.Should().BeFalse();
    }

    [Fact]
    public void Resolve_FordVotingTrustGifts_KeepOneBalancePerTrustInterest()
    {
        // Accession 0000037996-26-000182: gifts move shares between two voting-trust interests,
        // and the second gift of each carries a footnote the first does not.
        var rows = Parse("form4-ford-voting-trust-gifts.xml");

        Indirect(rows).Should().Equal(15_824, 134_728, 304_177, 1_274_398);
        InsiderPositionBalances.Resolve(rows).IndirectAmbiguous.Should().BeFalse();
    }

    [Fact]
    public void Resolve_ManeFundsSaleThenExercise_ChainEachFundsTrades()
    {
        // Accession 0000899140-26-000947: two funds sell one day and exercise warrants the next;
        // each line's footnote names that trade, not a separate vehicle.
        var rows = Parse("form4-mane-chained-see-footnotes.xml");

        Indirect(rows).Should().Equal(612_033, 3_106_937);
        InsiderPositionBalances.Resolve(rows).IndirectAmbiguous.Should().BeFalse();
    }

    [Fact]
    public void Resolve_DellSeeFootnoteHoldings_CountEachEntity()
    {
        // Accession 0001193125-26-421726: eighteen sales out of one partnership end at zero; four
        // "See footnote" holding lines are four entities.
        var rows = Parse("form4-dell-see-footnote-vehicles.xml");

        Indirect(rows).Should().Equal(0, 277, 305, 51_591, 52_295, 283_752);
        InsiderPositionBalances.Resolve(rows).IndirectAmbiguous.Should().BeFalse();
    }

    [Fact]
    public void Resolve_NelnetHoldingLinesNamedByBalanceFootnotes_CountEachLine()
    {
        // Accession 0001008886-26-000109: a trust's gift leaves 5,000 shares, then holding lines
        // list another "By Trust" at 5,000 and two "By GRAT" at 6,800 each. Each line's balance
        // carries the footnote naming its trust, so equal balances are separate vehicles.
        var rows = Parse("form4-nelnet-balance-footnoted-holdings.xml");

        Indirect(rows).Should().Equal(5_000, 5_000, 6_800, 6_800, 8_200, 10_000, 45_000, 45_192);
    }

    [Fact]
    public void Resolve_SchneiderTrustGiftRepeatedAsAHolding_CountsOnce()
    {
        // Accession 0000892712-26-000043: a gift out of "By Trusts" leaves 1,279,870, and a holding
        // line repeats that balance with no footnote naming another vehicle.
        var rows = Parse("form4-schneider-trust-gift-repeated.xml");

        Indirect(rows).Should().Equal(1_279_870);
        InsiderPositionBalances.Resolve(rows).IndirectAmbiguous.Should().BeFalse();
    }

    [Fact]
    public void Resolve_StrykerTradeWhoseBalanceFootnoteExplainsATransfer_StaysInItsTrust()
    {
        // Accession 0001242914-26-000008: the last "By Revocable Trust" sale starts from a balance
        // no earlier row left, and its balance footnote explains shares transferred in.
        var rows = Parse("form4-stryker-transfer-footnoted-sale.xml");

        Indirect(rows).Should().Equal(37_600, 2_600_815, 12_177_521);
    }

    [Fact]
    public void Resolve_OriginEsppFootnotedBalances_StayOneSpouseBalance()
    {
        // Accession 0001857896-26-000004: "By Spouse" trades whose balance footnotes count ESPP
        // purchases between them remain the spouse's one balance.
        var rows = Parse("form4-origin-espp-footnoted-balances.xml");

        Indirect(rows).Should().Equal(2_798);
    }

    [Fact]
    public void Resolve_LillyCeo_CountsEachTrustAndThe401k()
    {
        // Accession 0001538604-26-000004 attaches its trust footnote to the direct-or-indirect code.
        var rows = Parse("form4-lilly-ceo-vehicles.xml");

        Indirect(rows).Sum().Should().Be(137_065);
    }

    [Fact]
    public void Resolve_RowsNamingNoVehicle_KeepTheNewestBalance()
    {
        // Rows parsed before vehicles were recorded: two sales out of one trust chain, then a line
        // no trade connects, so the balances cannot be told apart.
        var date = new DateOnly(2026, 9, 18);
        var rows = new List<InsiderTransaction>
        {
            Unnamed(0, TransactionCode.Sale, 10_000, 980_531, date),
            Unnamed(1, TransactionCode.Sale, 10_000, 970_531, date),
            Unnamed(2, TransactionCode.Holding, 0, 15_017_750, date),
        };

        var closings = InsiderPositionBalances.Resolve(rows);

        closings.Rows.Single().SharesOwnedAfter.Should().Be(15_017_750);
        closings.IndirectAmbiguous.Should().BeTrue();
        InsiderPositionBalances.Resolve(rows.Take(2)).IndirectAmbiguous.Should().BeFalse();
    }

    [Fact]
    public void Holdings_TrustAndLlcSellingOneDay_NameEachVehicle()
    {
        // Accession 0001588670-26-000010 (Nvidia's CFO): sales out of her own account, a trust and an
        // LLC on one day, then holding lines for six more vehicles.
        var rows = new List<InsiderTransaction>
        {
            Vehicle(0, TransactionCode.Sale, 715, 923_322, null),
            Vehicle(1, TransactionCode.Sale, 1_907, 921_415, null),
            Vehicle(2, TransactionCode.Sale, 180, 92_880, "By Trust"),
            Vehicle(3, TransactionCode.Sale, 453, 92_427, "By Trust"),
            Vehicle(4, TransactionCode.Sale, 230, 722_704, "By Limited Liability Company"),
            Vehicle(5, TransactionCode.Sale, 471, 722_233, "By Limited Liability Company"),
            Vehicle(6, TransactionCode.Holding, 4_000, 4_000, "By immediate family member 1"),
        };

        var holdings = InsiderPositionBalances.Holdings(rows);

        rows.Select(row => holdings[row.Id])
            .Should()
            .Equal(
                null,
                null,
                "By Trust",
                "By Trust",
                "By Limited Liability Company",
                "By Limited Liability Company",
                "By immediate family member 1"
            );
        Indirect(rows).Should().Equal(4_000, 92_427, 722_233);
    }

    [Fact]
    public void Holdings_TwoFundsUnderOneStatedVehicle_NameEachByTheFootnotesItCites()
    {
        // Accession 0001193125-26-451994: two funds buy on two days, every line "See Footnotes"; the
        // balances chain per fund, and each fund cites its own footnotes.
        var rows = new List<InsiderTransaction>
        {
            Vehicle(
                0,
                TransactionCode.Purchase,
                8_742,
                1_678_469,
                "See Footnotes",
                "F1",
                "F2",
                "F3"
            ),
            Vehicle(
                1,
                TransactionCode.Purchase,
                151_916,
                20_343_130,
                "See Footnotes",
                "F2",
                "F3",
                "F4"
            ),
            Vehicle(
                2,
                TransactionCode.Purchase,
                4_703,
                1_683_172,
                "See Footnotes",
                "F1",
                "F2",
                "F3"
            ),
            Vehicle(
                3,
                TransactionCode.Purchase,
                81_729,
                20_424_859,
                "See Footnotes",
                "F2",
                "F3",
                "F4"
            ),
        };

        var holdings = InsiderPositionBalances.Holdings(rows);

        rows.Select(row => holdings[row.Id])
            .Should()
            .Equal(
                "See Footnotes (F1, F2, F3)",
                "See Footnotes (F2, F3, F4)",
                "See Footnotes (F1, F2, F3)",
                "See Footnotes (F2, F3, F4)"
            );
        Indirect(rows).Should().Equal(1_683_172, 20_424_859);
    }

    [Fact]
    public void Holdings_BalancesOfOneVehicleCitedAlike_NameEachByItsPlace()
    {
        // A trust's sale, then a holding line under the same name and footnote that repeats no
        // balance, then a sale out of that second balance.
        var rows = new List<InsiderTransaction>
        {
            Vehicle(0, TransactionCode.Sale, 1_000, 5_000, "By Trust", "F1"),
            Vehicle(1, TransactionCode.Holding, 6_800, 6_800, "By Trust", "F1"),
            Vehicle(2, TransactionCode.Sale, 200, 6_600, "By Trust", "F1"),
        };

        var holdings = InsiderPositionBalances.Holdings(rows);

        rows.Select(row => holdings[row.Id])
            .Should()
            .Equal(
                "By Trust (holding 1 of 2)",
                "By Trust (holding 2 of 2)",
                "By Trust (holding 2 of 2)"
            );
        InsiderPositionBalances.Resolve(rows).IndirectAmbiguous.Should().BeTrue();
    }

    [Fact]
    public void Holdings_RowsNamingNoVehicle_StayOneUnnamedHolding()
    {
        var date = new DateOnly(2026, 9, 18);
        var rows = new List<InsiderTransaction>
        {
            Unnamed(0, TransactionCode.Sale, 10_000, 980_531, date),
            Unnamed(1, TransactionCode.Holding, 0, 15_017_750, date),
        };

        InsiderPositionBalances.Holdings(rows).Values.Should().Equal(null, null);
    }

    [Fact]
    public void Holdings_TrustsEachGivenSharesOnOneDay_AreEachTheirOwnHolding()
    {
        // Accession 0001008886-26-000223, as stored: a GRAT gives 1,360 shares to each of three
        // trusts, twice. Each trust's balance cites its own footnote, and each second gift starts
        // from the balance a first gift left, so the first three gifts were three trusts.
        var day = new DateOnly(2026, 10, 5);
        var rows = new List<InsiderTransaction>
        {
            Filed(0, day, TransactionCode.Gift, AcquiredDisposed.Disposed, 4_080, 0, "By GRAT"),
            Filed(
                1,
                day,
                TransactionCode.Gift,
                AcquiredDisposed.Acquired,
                1_360,
                3_860,
                "By Trust",
                "F2"
            ),
            Filed(
                2,
                day,
                TransactionCode.Gift,
                AcquiredDisposed.Acquired,
                1_360,
                6_360,
                "By Trust",
                "F3"
            ),
            Filed(
                3,
                day,
                TransactionCode.Gift,
                AcquiredDisposed.Acquired,
                1_360,
                11_360,
                "By Trust",
                "F4"
            ),
            Filed(4, day, TransactionCode.Gift, AcquiredDisposed.Disposed, 4_080, 0, "By GRAT"),
            Filed(
                5,
                day,
                TransactionCode.Gift,
                AcquiredDisposed.Acquired,
                1_360,
                5_220,
                "By Trust",
                "F2"
            ),
            Filed(
                6,
                day,
                TransactionCode.Gift,
                AcquiredDisposed.Acquired,
                1_360,
                7_720,
                "By Trust",
                "F3"
            ),
            Filed(
                7,
                day,
                TransactionCode.Gift,
                AcquiredDisposed.Acquired,
                1_360,
                12_720,
                "By Trust",
                "F4"
            ),
        };

        var holdings = InsiderPositionBalances.Holdings(rows);

        rows.Skip(1)
            .Take(3)
            .Select(row => holdings[row.Id])
            .Should()
            .Equal(
                "By Trust (holding 1 of 3)",
                "By Trust (holding 2 of 3)",
                "By Trust (holding 3 of 3)"
            );
        rows.Skip(5)
            .Select(row => holdings[row.Id])
            .Should()
            .Equal(rows.Skip(1).Take(3).Select(row => holdings[row.Id]));
        Indirect(rows).Should().Equal(0, 5_220, 7_720, 12_720);
    }

    [Fact]
    public void Resolve_GiftsEachOpeningATrust_CountEachTrust()
    {
        // Accession 0001114923-26-000003, as stored: an LLC gives 92,850 shares, and three gifts of
        // 30,950 each leave a trust holding 30,950, so each opens its own balance.
        var day = new DateOnly(2026, 11, 17);
        var rows = new List<InsiderTransaction>
        {
            Filed(
                0,
                day,
                TransactionCode.Gift,
                AcquiredDisposed.Disposed,
                92_850,
                159_650,
                "by LLC",
                "F2"
            ),
            Filed(
                1,
                day,
                TransactionCode.Gift,
                AcquiredDisposed.Acquired,
                30_950,
                30_950,
                "by trust",
                "F1"
            ),
            Filed(
                2,
                day,
                TransactionCode.Gift,
                AcquiredDisposed.Acquired,
                30_950,
                30_950,
                "by trust",
                "F1"
            ),
            Filed(
                3,
                day,
                TransactionCode.Gift,
                AcquiredDisposed.Acquired,
                30_950,
                30_950,
                "by trust",
                "F1"
            ),
        };

        Indirect(rows).Should().Equal(30_950, 30_950, 30_950, 159_650);
    }

    [Fact]
    public void Resolve_PlanAccrualsFootnotedPerQuarter_StayOneBalance()
    {
        // Accession 0001174850-26-000037, as stored: a deferred compensation plan accrues 7 shares a
        // quarter, and reinvested dividends move the balance between them. Each quarter's balance
        // cites its own footnote, which explains the move rather than naming another plan.
        const string plan =
            "By Nicolet National Bank Deferred Compensation Plan For Non-employee Directors";
        var rows = new List<InsiderTransaction>
        {
            Filed(
                0,
                new DateOnly(2025, 10, 21),
                TransactionCode.Award,
                AcquiredDisposed.Acquired,
                7,
                1_958,
                plan,
                "F2"
            ),
            Filed(
                1,
                new DateOnly(2026, 1, 20),
                TransactionCode.Award,
                AcquiredDisposed.Acquired,
                7,
                1_970,
                plan,
                "F4"
            ),
        };

        Indirect(rows).Should().Equal(1_970);
    }

    [Fact]
    public void Resolve_SameDayRowsRestatingOneBalance_StayOneBalance()
    {
        // Accession 0001104659-23-128793, as stored: a purchase and a sale of 268,630 shares on one
        // day each print the closing balance, under their own balance footnotes.
        var day = new DateOnly(2023, 12, 21);
        var rows = new List<InsiderTransaction>
        {
            Filed(
                0,
                day,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                268_630,
                679_580,
                "See footnotes",
                "F1",
                "F3"
            ),
            Filed(
                1,
                day,
                TransactionCode.Sale,
                AcquiredDisposed.Disposed,
                268_630,
                679_580,
                "See footnotes",
                "F2",
                "F3"
            ),
        };

        Indirect(rows).Should().Equal(679_580);
    }

    // An indirect row as stored: its vehicle as filed, the balance footnote it cites and the
    // footnotes on its nature of ownership.
    private static InsiderTransaction Filed(
        int order,
        DateOnly date,
        TransactionCode code,
        AcquiredDisposed direction,
        long shares,
        long ownedAfter,
        string nature,
        string balanceFootnote = null,
        string natureFootnote = null
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            TransactionOrder = order,
            TransactionDate = date,
            TransactionCode = code,
            Shares = shares,
            AcquiredDisposed = direction,
            SharesOwnedAfter = ownedAfter,
            OwnershipNature = OwnershipNature.Indirect,
            NatureOfOwnership = nature,
            OwnershipNatureFootnoteIds = natureFootnote == null ? [] : [natureFootnote],
            BalanceFootnoteIds = balanceFootnote == null ? [] : [balanceFootnote],
            SecurityTitle = "Common Stock",
            SecurityKind = InsiderSecurityKind.NonDerivative,
        };

    // A row of one filing dated 20 March 2026: held directly when it names no vehicle, otherwise
    // through the vehicle and footnotes it cites. Purchases acquire, every other code disposes.
    private static InsiderTransaction Vehicle(
        int order,
        TransactionCode code,
        long shares,
        long ownedAfter,
        string nature,
        params string[] footnotes
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            TransactionOrder = order,
            TransactionDate = new DateOnly(2026, 3, 20),
            TransactionCode = code,
            Shares = shares,
            AcquiredDisposed = code is TransactionCode.Purchase or TransactionCode.Holding
                ? AcquiredDisposed.Acquired
                : AcquiredDisposed.Disposed,
            SharesOwnedAfter = ownedAfter,
            OwnershipNature = nature == null ? OwnershipNature.Direct : OwnershipNature.Indirect,
            NatureOfOwnership = nature,
            OwnershipNatureFootnoteIds = [.. footnotes],
            SecurityTitle = "Common",
            SecurityKind = InsiderSecurityKind.NonDerivative,
        };

    private static InsiderTransaction Unnamed(
        int order,
        TransactionCode code,
        long shares,
        long ownedAfter,
        DateOnly date
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            TransactionOrder = order,
            TransactionDate = date,
            TransactionCode = code,
            Shares = shares,
            AcquiredDisposed = AcquiredDisposed.Disposed,
            SharesOwnedAfter = ownedAfter,
            OwnershipNature = OwnershipNature.Indirect,
            SecurityTitle = "Common Stock",
            SecurityKind = InsiderSecurityKind.NonDerivative,
        };
}
