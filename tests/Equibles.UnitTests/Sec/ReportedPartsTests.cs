using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Short-term debt summed from the current borrowings a company states by type, in millions of euros. Wolters Kluwer
/// states no total: 500 of current bonds and 221 of other current borrowings on 31 December 2025 (0 and 359 a year
/// earlier), beside 57 of current lease liabilities, and its reports are stored twice. Safran states its borrowings on
/// its own line (2,605) and Schneider its other current financial liabilities (2,859), neither a borrowing by type. A
/// fact under the <see cref="Constructed"/> accession is made up for its test.
/// </summary>
public class ReportedPartsTests
{
    private const string Constructed = "0000000000-00-000000";
    private const string Bonds = "CurrentBondsIssuedAndCurrentPortionOfNoncurrentBondsIssued";
    private const string OtherBorrowings =
        "OtherCurrentBorrowingsAndCurrentPortionOfOtherNoncurrentBorrowings";
    private const string Loans = "CurrentLoansReceivedAndCurrentPortionOfNoncurrentLoansReceived";
    private const string BankLoans =
        "CurrentBankLoansReceivedAndCurrentPortionOfNoncurrentBankLoansReceived";
    private const string Leases = "CurrentLeaseLiabilities";
    private const string CurrentLiabilities = "CurrentLiabilities";
    private const string OtherFinancialLiabilities = "OtherCurrentFinancialLiabilities";
    private const string SafranBorrowings = "safran:CurrentInterestBearingFinancialLiabilities";

    private static readonly AnchoredStandIn Debt = AnchoredStandIns.ShortTermDebt;

    private static readonly string[] Tags =
    [
        Bonds,
        OtherBorrowings,
        Loans,
        BankLoans,
        Leases,
        CurrentLiabilities,
        OtherFinancialLiabilities,
        SafranBorrowings,
    ];

    private static readonly Dictionary<string, Guid> ConceptIds = Tags.ToDictionary(
        tag => tag,
        _ => Guid.NewGuid()
    );

    private static readonly Dictionary<Guid, string> TagById = ConceptIds.ToDictionary(
        pair => pair.Value,
        pair => pair.Key
    );

    private sealed record Report(Guid IssuerId, Guid DocumentId, string Accession, string Filed);

    private static readonly Guid WoltersKluwer = Guid.NewGuid();

    private static readonly Report WoltersKluwer2025 = new(
        WoltersKluwer,
        new Guid("ce83b157-7815-428f-a10d-1d4af139fae7"),
        "724500TEM53I0U077B74-20251231-NL",
        "2026-03-18"
    );

    // The same FY2025 report stored a second time, a week earlier.
    private static readonly Report WoltersKluwer2025Copy = new(
        WoltersKluwer,
        new Guid("c11d3372-1b95-4733-9c88-558dcb378059"),
        "3c945d776ac6491287379edb8f3c7c6d",
        "2026-03-11"
    );

    private static readonly Report WoltersKluwer2024 = new(
        WoltersKluwer,
        new Guid("da111b86-1876-49f3-bdad-b9eacf09c387"),
        "724500TEM53I0U077B74-20241231-NL",
        "2025-03-18"
    );

    private static readonly Report Safran = new(
        Guid.NewGuid(),
        new Guid("b94c043a-51bc-4098-8fac-1b4377ee0ada"),
        "969500UIC89GT3UL7L24-20251231-FR",
        "2026-04-07"
    );

    private static readonly Report Schneider = new(
        Guid.NewGuid(),
        new Guid("af6fa700-bcc2-4248-94f8-4b481a1e26b3"),
        "969500A1YF1XUYYXS284-20251231-FR",
        "2026-04-07"
    );

    private static FinancialFact Balance(
        Report report,
        string tag,
        int year,
        decimal millions,
        string accession = null
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = report.IssuerId,
            DocumentId = report.DocumentId,
            FinancialConceptId = ConceptIds[tag],
            Unit = "EUR",
            PeriodType = FactPeriodType.Instant,
            PeriodStart = new DateOnly(year, 12, 31),
            PeriodEnd = new DateOnly(year, 12, 31),
            Value = millions * 1_000_000m,
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.EsefAnnualReport,
            FiledDate = DateOnly.Parse(report.Filed),
            AccessionNumber = accession ?? report.Accession,
            DimensionsKey = "",
        };

    // Each Wolters Kluwer report states both years' balances alike.
    private static readonly (string Tag, decimal Millions)[] WoltersKluwer2025Amounts =
    [
        (Bonds, 500m),
        (OtherBorrowings, 221m),
        (Leases, 57m),
        (CurrentLiabilities, 4_058m),
    ];

    private static readonly (string Tag, decimal Millions)[] WoltersKluwer2024Amounts =
    [
        (Bonds, 0m),
        (OtherBorrowings, 359m),
        (Leases, 63m),
        (CurrentLiabilities, 3_784m),
    ];

    private static FinancialFact[] WoltersKluwerBalances(Report report, int year)
    {
        var amounts = year == 2025 ? WoltersKluwer2025Amounts : WoltersKluwer2024Amounts;
        return amounts.Select(a => Balance(report, a.Tag, year, a.Millions)).ToArray();
    }

    private static List<FinancialFact> Sums(
        IEnumerable<FinancialFact> facts,
        params Guid[] anchoredDocuments
    ) => Debt.Parts.Sums([.. facts], TagById, anchoredDocuments.ToHashSet(), Debt.ConceptId);

    [Fact]
    public void Sums_WoltersKluwerReportStoredTwice_ReadsOneSumWithoutLeases()
    {
        var sums = Sums([
            .. WoltersKluwerBalances(WoltersKluwer2025, 2025),
            .. WoltersKluwerBalances(WoltersKluwer2025Copy, 2025),
        ]);

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(721_000_000m);
        sum.PeriodEnd.Should().Be(new DateOnly(2025, 12, 31));
        sum.AccessionNumber.Should().Be(WoltersKluwer2025.Accession);
        Debt.IsStandIn(sum).Should().BeTrue();
        AnchoredStandIns.MarkerFor(sum).Should().Be("(sum)");
        AnchoredStandIns.NoteFor(sum).Should().Be(Debt.Note);
    }

    [Fact]
    public void Sums_WoltersKluwerYearWithNoBonds_CountsTheZeroLine()
    {
        var sums = Sums([
            .. WoltersKluwerBalances(WoltersKluwer2024, 2024),
            .. WoltersKluwerBalances(WoltersKluwer2025, 2024),
            .. WoltersKluwerBalances(WoltersKluwer2025Copy, 2024),
        ]);

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(359_000_000m);
        sum.AccessionNumber.Should().Be(WoltersKluwer2025.Accession);
    }

    [Fact]
    public void Sums_SafranBorrowingsOnItsOwnLine_GiveNone()
    {
        var sums = Sums([
            Balance(Safran, SafranBorrowings, 2025, 2_605m),
            Balance(Safran, OtherFinancialLiabilities, 2025, 174m),
        ]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_SchneiderOtherCurrentFinancialLiabilities_GiveNone()
    {
        var sums = Sums([
            Balance(Schneider, OtherFinancialLiabilities, 2025, 2_859m),
            Balance(Schneider, CurrentLiabilities, 2025, 18_506m),
        ]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_ReportAnchoringACompanyBorrowingLine_GivesNone()
    {
        var balances = WoltersKluwerBalances(WoltersKluwer2025, 2025);

        var sums = Sums(balances, WoltersKluwer2025.DocumentId);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_OneTypeStated_GivesNone()
    {
        var sums = Sums([Balance(WoltersKluwer2025, OtherBorrowings, 2025, 221m)]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_LoansBesideTheBankLoansWithinThem_GiveNone()
    {
        var sums = Sums([
            Balance(WoltersKluwer2025, Loans, 2025, 300m, Constructed),
            Balance(WoltersKluwer2025, BankLoans, 2025, 200m, Constructed),
        ]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_SumAboveCurrentLiabilities_GivesNone()
    {
        var sums = Sums([
            Balance(WoltersKluwer2025, Bonds, 2025, 500m),
            Balance(WoltersKluwer2025, OtherBorrowings, 2025, 221m),
            Balance(WoltersKluwer2025, CurrentLiabilities, 2025, 700m, Constructed),
        ]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_OneLineStatedTwiceWithDifferentFigures_GivesNone()
    {
        var sums = Sums([
            .. WoltersKluwerBalances(WoltersKluwer2025, 2025),
            Balance(WoltersKluwer2025, OtherBorrowings, 2025, 240m, Constructed),
        ]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Fold_YearTheAliasStates_KeepsTheStatedTotal()
    {
        var sum = Sums(WoltersKluwerBalances(WoltersKluwer2025, 2025)).Single();
        var stated = Balance(WoltersKluwer2025, Bonds, 2025, 750m, Constructed);
        stated.FinancialConceptId = Guid.NewGuid();
        var priority = new Dictionary<Guid, int> { [stated.FinancialConceptId] = 0 };

        var (facts, _) = Debt.Fold([stated], [sum], priority, new HashSet<Guid>());

        facts.Should().ContainSingle().Which.Should().BeSameAs(stated);
    }
}
