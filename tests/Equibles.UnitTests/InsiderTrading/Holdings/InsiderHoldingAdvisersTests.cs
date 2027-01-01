using Equibles.CorporateActions.Data.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings;
using Equibles.InsiderTrading.Repositories.Holdings.Models;

namespace Equibles.UnitTests.InsiderTrading.Holdings;

// Notes of filed Forms 4, shortened: a 13F filer a note puts in charge of a block may report it too,
// so the block stays counted and is taken out of the lowest total.
public class InsiderHoldingAdvisersTests
{
    private static readonly InsiderHoldingsIssuer Issuer = new(
        "IES Holdings, Inc.",
        new HashSet<string> { "100" }
    );

    private static readonly (string Cik, string Name)[] Filers =
    [
        ("100", "IES Holdings, Inc."),
        ("101", "FAIRHOLME CAPITAL MANAGEMENT LLC"),
        ("102", "Canaan Partners XI LLC"),
        ("103", "Steamboat Capital Partners, LLC"),
        ("104", "Sarissa Capital Management LP"),
        ("105", "Madison Avenue Partners, LP"),
        ("106", "Garden Investment Management, L.P."),
        ("107", "MHR Fund Management LLC"),
        ("108", "Liberty 77 Capital L.P."),
        ("109", "Bain Capital Investors, LLC"),
        ("110", "Atairos Partners GP, Inc."),
        ("111", "CDC Financial, Inc."),
        ("112", "Kayne Anderson Capital Advisors LP"),
        ("113", "ARES MANAGEMENT LLC"),
        ("114", "ONE CAPITAL MANAGEMENT, LLC"),
        ("115", "INVESTMENT PARTNERS, LTD."),
        ("116", "CAPITAL MANAGEMENT CORP"),
        ("117", "Twin Advisors LLC"),
        ("118", "TWIN ADVISORS, L.L.C."),
        ("119", "OrbiMed Advisors LLC"),
    ];

    [Theory]
    [InlineData(
        "Securities held by The Fairholme Fund. Fairholme Capital Management, LLC (\"Fairholme\") may be deemed to have beneficial ownership because Fairholme serves as the investment manager to the Fairholme Fund."
    )]
    [InlineData(
        "Shares held directly by Canaan XI, L.P. (the \"Canaan Fund\"). The sole general partner of the Canaan Fund is Canaan Partners XI LLC (\"Canaan XI\")."
    )]
    [InlineData(
        "Ownership of Steamboat Capital Partners Master Fund, LP (Master) which has delegated investment discretion to Steamboat Capital Partners, LLC (IA)."
    )]
    // Held by the filer or by its funds, so the note proves neither.
    [InlineData(
        "Consists of shares that are held by Sarissa Capital Management LP (\"Sarissa Capital\") or by the funds (the \"Sarissa Funds\") for which Sarissa Capital serves as investment advisor."
    )]
    [InlineData("These shares are held by funds managed by Madison Avenue Partners, LP.")]
    [InlineData(
        "Reflects securities held directly by GI SPV I. Mr. Garden is the sole member of Garden Investment Management GP, LLC, which serves as the general partner of Garden Investment Management, L.P., which serves as the management company for GI SPV I."
    )]
    [InlineData(
        "Held for the account of MHR Capital Partners Master Account LP (\"Master Account\"). MHR Fund Management LLC has an investment management agreement with Master Account pursuant to which it has the power to vote and to dispose of the shares held for the account of Master Account."
    )]
    [InlineData(
        "Held by Liberty Strategic Holdings, LLC (the \"Liberty Purchaser\"). Liberty 77 Capital L.P., a Delaware limited partnership, is the investment manager of the members of the Liberty Purchaser and manager of the Liberty Purchaser."
    )]
    [InlineData(
        "GP VI is the general partner of OPI VI. OrbiMed Advisors LLC exercises voting and investment power over the shares held by OPI VI."
    )]
    public void Count_ANotePutsA13FFilerInCharge_CountsTheBlockButLeavesItOpen(string note) =>
        Count(Reported(note)).Should().Be(new InsiderHoldingsCount(1_000_000, 0));

    [Theory]
    // An address, an officer's title, a disclaimer.
    [InlineData("C/O Ares Management LLC, 245 Park Avenue, New York.")]
    [InlineData(
        "Mr. Rabil is the Chief Executive Officer of Kayne Anderson Capital Advisors, L.P. and holds these shares for himself."
    )]
    [InlineData(
        "Kayne Anderson Capital Advisors, L.P. disclaims beneficial ownership of the shares except to the extent of its pecuniary interest."
    )]
    // A chain of affiliates, and a manager of the vehicle's general partner rather than the vehicle.
    [InlineData(
        "Held directly by A-PQ Holdings. Atairos Partners GP, Inc. is the general partner of Atairos Partners, L.P., which is the sole voting shareholder of Atairos Group, Inc., the sole member of A-PQ Holdings."
    )]
    [InlineData(
        "Shares held by Stoney Lonesome HF LP. CDC Financial, Inc. is the managing member of the general partner of Stoney Lonesome HF LP."
    )]
    [InlineData(
        "Held of record by Catalys Pacific Fund, LP. Madison Avenue Partners, LP is the general partner of Catalys Pacific Fund GP, LP."
    )]
    [InlineData(
        "Held by Persian Road I, LP. Madison Avenue Partners, LP is the manager of Persian GP LLC, the general partner of Persian Road I, LP."
    )]
    [InlineData(
        "Atairos Partners GP, Inc. may be deemed to share beneficial ownership of the shares held by A-PQ Holdings."
    )]
    // Advice that leaves these shares out.
    [InlineData(
        "Held by Madison Fund LP. Madison Avenue Partners, LP is the investment adviser to Madison Fund LP. It does not have investment discretion over these shares."
    )]
    // The issuer itself, names that are the end of a longer one, and a name two filers share.
    [InlineData("Held by a fund managed by IES Holdings, Inc.")]
    [InlineData(
        "Held by SR One Capital Fund I, LP. SR One Capital Management, LLC is the investment manager of SR One Capital Fund I, LP."
    )]
    [InlineData("Held by a fund managed by FortuneX Investment Partners Limited.")]
    [InlineData(
        "Held by a separately managed account for which Luther King Capital Management Corporation serves as investment advisor."
    )]
    [InlineData("Held by a fund managed by Twin Advisors LLC.")]
    // Another class, and another balance.
    [InlineData("Class B shares held by funds managed by Madison Avenue Partners, LP.")]
    [InlineData("Includes 9,000,000 shares held by funds managed by Madison Avenue Partners, LP.")]
    public void Count_ANoteGivesNo13FFilerThisBlock_LeavesItCertain(string note) =>
        Count(Reported(note, title: "Class A Common Stock"))
            .Should()
            .Be(new InsiderHoldingsCount(1_000_000, 1_000_000));

    [Fact]
    public void Count_TheNoteStatesTheManagedPart_DoubtsOnlyThatPart()
    {
        // Kestra Medical, with a split after the filing: the note still counts as filed.
        var split = new StockSplit
        {
            EffectiveDate = new DateOnly(2026, 8, 1),
            Numerator = 2,
            Denominator = 1,
        };

        var count = Count(
            [split],
            Reported(
                "Represents 700,000 common shares held directly by Bain Charger Holdings, L.P. (\"Bain Charger\") and 300,000 common shares held directly by West Affum Holdings, L.P. Mr. Schwartz is a Partner of Bain Capital Investors, LLC, which is the general partner of Bain Charger."
            )
        );

        count.Should().Be(new InsiderHoldingsCount(2_000_000, 600_000));
    }

    [Fact]
    public void Count_APersonsOwnDirectShares_StayCertainWhateverTheNoteNames()
    {
        var direct = Row("Common Stock", 1_000_000, "F1");

        var count = Count(
            Filing(
                "1",
                "Smith Jane",
                "2026-06-01",
                "Managed by Madison Avenue Partners, LP.",
                direct
            )
        );

        count.Should().Be(new InsiderHoldingsCount(1_000_000, 1_000_000));
    }

    [Fact]
    public void Count_TwoFundsOfOneAdviser_StayTwoHoldingsWhoseDoubtsAddUp()
    {
        var first = Filing(
            "1",
            "Smith Jane",
            "2026-06-01",
            "Held by Madison Fund I LP, managed by Madison Avenue Partners, LP.",
            Indirect(40_000)
        );
        var second = Filing(
            "2",
            "Doe Robert",
            "2026-07-01",
            "Held by Madison Fund II LP, managed by Madison Avenue Partners, LP.",
            Indirect(30_000)
        );

        Count(first).LeavesFloatOpen(1_000_000).Should().BeFalse();
        Count(second).LeavesFloatOpen(1_000_000).Should().BeFalse();
        var both = Count(first, second);
        both.Should().Be(new InsiderHoldingsCount(70_000, 0));
        both.LeavesFloatOpen(1_000_000).Should().BeTrue();
    }

    [Fact]
    public void Count_ABlockInDoubtTwice_IsTakenOutOnce()
    {
        // Two reports of one vehicle that never agreed: one may be counted twice, and the other may
        // be in the adviser's own report.
        const string note = "Held by Madison Fund LP, managed by Madison Avenue Partners, LP.";

        var count = Count(
            Filing("1", "Smith Jane", "2026-06-01", note, Indirect(400_000)),
            Filing("2", "Doe Robert", "2026-07-01", note, Indirect(300_000)),
            Filing("3", "Roe Ann", "2026-07-01", "", Row("Common Stock", 50_000))
        );

        count.Should().Be(new InsiderHoldingsCount(750_000, 50_000));
    }

    private static TestFiling Reported(string note, string title = "Common Stock") =>
        Filing("1", "Smith Jane", "2026-06-01", note, Indirect(1_000_000, title));

    private static TestFiling Filing(
        string cik,
        string name,
        string filed,
        string note,
        InsiderTransaction row
    ) =>
        new TestFiling(cik, name, DateOnly.Parse(filed), [row]).With(
            notes: new() { ["F1"] = note }
        );

    private static InsiderTransaction Indirect(long owned, string title = "Common Stock")
    {
        var row = Row(title, owned, "F1");
        row.OwnershipNature = OwnershipNature.Indirect;
        row.NatureOfOwnership = "See footnote";
        return row;
    }

    private static InsiderTransaction Row(string title, long owned, params string[] notes) =>
        new()
        {
            SecurityTitle = title,
            SharesOwnedAfter = owned,
            Shares = owned,
            TransactionCode = TransactionCode.Holding,
            OwnershipNature = OwnershipNature.Direct,
            OwnershipNatureFootnoteIds = [.. notes],
        };

    private static InsiderHoldingsCount Count(params TestFiling[] filings) => Count([], filings);

    private static InsiderHoldingsCount Count(
        List<StockSplit> splits,
        params TestFiling[] filings
    ) =>
        InsiderHoldings.Count(
            filings.Select((filing, index) => filing.Build(index)).ToList(),
            Issuer,
            InsiderHolderDirectory.OfInstitutions(Filers),
            Filers.Select(filer => filer.Cik).ToHashSet(),
            splits
        );
}
