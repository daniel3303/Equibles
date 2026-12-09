using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Debt totalled from the borrowings a company states by type, in millions. Wolters Kluwer states no short-term debt
/// total: 500 of current bonds and 221 of other current borrowings on 31 December 2025 (0 and 359 a year earlier),
/// beside 57 of current lease liabilities; its reports are stored twice, and only the copies filed later store
/// anchors. Elecnor states 19.32 of loans and 11.5 of other borrowings beside 81.811 of issued securities on a line of
/// its own under current liabilities, Volvo Car 1,500 of bonds and 922 of loans beside 1,570 of interest-bearing
/// other current liabilities, and Solaria 149.747 of bonds and 84.643 of loans beside 252.141 of debt instruments.
/// Safran states no type: its borrowings sit on a line of its own (2,605). A fact under the
/// <see cref="Constructed"/> accession is made up for its test.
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
    private const string CurrentFinancialLiabilities = "CurrentFinancialLiabilities";
    private const string OtherFinancialLiabilities = "OtherCurrentFinancialLiabilities";
    private const string OtherNoncurrentFinancialLiabilities =
        "OtherNoncurrentFinancialLiabilities";
    private const string DebtInstruments = "CurrentDebtInstrumentsIssued";
    private const string CurrentLiabilitiesOtherThanHeldForSale =
        "CurrentLiabilitiesOtherThanLiabilitiesIncludedInDisposalGroupsClassifiedAsHeldForSale";
    private const string NoncurrentBonds = "NoncurrentPortionOfNoncurrentBondsIssued";
    private const string NoncurrentLoans = "NoncurrentPortionOfNoncurrentLoansReceived";
    private const string NoncurrentOtherBorrowings = "NoncurrentPortionOfOtherNoncurrentBorrowings";
    private const string NoncurrentLiabilities = "NoncurrentLiabilities";

    private static readonly AnchoredStandIn Debt = AnchoredStandIns.ShortTermDebt;

    private static readonly string[] Tags =
    [
        Bonds,
        OtherBorrowings,
        Loans,
        BankLoans,
        Leases,
        CurrentLiabilities,
        CurrentFinancialLiabilities,
        OtherFinancialLiabilities,
        DebtInstruments,
        NoncurrentBonds,
        NoncurrentLoans,
        NoncurrentOtherBorrowings,
        NoncurrentLiabilities,
        OtherNoncurrentFinancialLiabilities,
    ];

    private static readonly Dictionary<string, Guid> ConceptIds = Tags.ToDictionary(
        tag => tag,
        _ => Guid.NewGuid()
    );

    private static readonly Dictionary<Guid, string> TagById = ConceptIds.ToDictionary(
        pair => pair.Value,
        pair => pair.Key
    );

    private static readonly string[] Totals = FinancialConceptAliases.TryResolve(
        Debt.Alias,
        out var family
    )
        ? [.. family.Where(r => r.Taxonomy == FactTaxonomy.IfrsFull).Select(r => r.Tag)]
        : [];

    private sealed record Report(Guid IssuerId, Guid DocumentId, string Accession, string Filed);

    private static readonly Guid WoltersKluwer = Guid.NewGuid();

    private static readonly Report WoltersKluwer2025 = new(
        WoltersKluwer,
        new Guid("ce83b157-7815-428f-a10d-1d4af139fae7"),
        "724500TEM53I0U077B74-20251231-NL",
        "2026-03-18"
    );

    // The same FY2025 report stored a second time, a week earlier and without anchors.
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

    // The FY2023 report, stored without anchors.
    private static readonly Report WoltersKluwer2023 = new(
        WoltersKluwer,
        new Guid("e76f1380-98c5-482a-96b7-323506439607"),
        "724500TEM53I0U077B74-20231231-NL",
        "2024-03-18"
    );

    private static readonly Report Elecnor = new(
        Guid.NewGuid(),
        new Guid("1b82d86f-b3d0-40fb-859c-f020ceec8b1d"),
        "95980020140005491250-20251231-ES",
        "2026-10-20"
    );

    private static readonly Report VolvoCar = new(
        Guid.NewGuid(),
        new Guid("319c5ede-b425-46ef-8289-a336ac9ac20c"),
        "5299000EAMGGBEYP7J33-20251231-SE",
        "2026-10-26"
    );

    private static readonly Report Solaria = new(
        Guid.NewGuid(),
        new Guid("8dfe7bb7-04ee-4e71-b510-b94de76a6756"),
        "959800PM2YJU406K2789-20251231-ES",
        "2026-10-20"
    );

    // The FY2024 report, which states the 31 December 2023 balances beside its own.
    private static readonly Report Ascopiave = new(
        Guid.NewGuid(),
        new Guid("787c7bba-a6b0-4e7c-9d7d-6c7fe393a0e4"),
        "815600ABFF26D15A4920-20241231-IT",
        "2025-04-15"
    );

    private static readonly Report Safran = new(
        Guid.NewGuid(),
        new Guid("b94c043a-51bc-4098-8fac-1b4377ee0ada"),
        "969500UIC89GT3UL7L24-20251231-FR",
        "2026-04-07"
    );

    // The copy of Merlin Properties' FY2025 report filed last, which stores anchors.
    private static readonly Report Merlin = new(
        Guid.NewGuid(),
        new Guid("9cd2970d-a48a-4e4e-bfbe-138ee4b61e53"),
        "959800L8KD863DP30X04-20251231-PT",
        "2026-10-22"
    );

    private static readonly Report BalfourBeatty = new(
        Guid.NewGuid(),
        new Guid("bd799fdf-1a75-45fa-b712-e4cd9a95d248"),
        "CT4UIJ3TUKGYYHMENQ17-20251231-GB",
        "2026-04-07"
    );

    // H&M's FY2025 report, the copy filed last, which stores anchors; its year ends on 30 November.
    private static readonly Report HM = new(
        Guid.NewGuid(),
        new Guid("cdfbd629-0599-4e8b-98b2-852dbd1dc223"),
        "529900O5RR7R39FRDM42-20251130-SE",
        "2026-10-26"
    );

    // Copel's FY2025 annual report on Form 20-F, filed without anchors as every SEC filing is.
    private static readonly Report Copel = new(
        Guid.NewGuid(),
        new Guid("d0d744a9-1324-4561-99f2-ed170d6bba07"),
        "0002070979-26-000155",
        "2026-04-16"
    );

    // Protektor's FY2023 report, the newest to state 31 December 2022.
    private static readonly Report Protektor = new(
        Guid.NewGuid(),
        new Guid("48db818e-9ec4-4cce-971d-10b2bb1402f0"),
        "259400S4CET5WLMVY919-20231231-PL",
        "2024-05-08"
    );

    // Czerwona Torebka's FY2023 report, the newest to state loans at 31 December 2023.
    private static readonly Report CzerwonaTorebka = new(
        Guid.NewGuid(),
        new Guid("cf1279db-9508-4518-a0b7-302fdab74c42"),
        "259400VXHWE4T5N04P07-20231231-PL",
        "2024-05-02"
    );

    // The reports that store anchors.
    private static readonly HashSet<Guid> AnchoredReports =
    [
        WoltersKluwer2025.DocumentId,
        WoltersKluwer2024.DocumentId,
        Elecnor.DocumentId,
        VolvoCar.DocumentId,
        Solaria.DocumentId,
        Ascopiave.DocumentId,
        Safran.DocumentId,
        Protektor.DocumentId,
        CzerwonaTorebka.DocumentId,
        Merlin.DocumentId,
        BalfourBeatty.DocumentId,
        HM.DocumentId,
    ];

    private static FinancialFact Balance(
        Report report,
        string tag,
        int year,
        decimal millions,
        string accession = null,
        string unit = "EUR",
        int month = 12,
        int day = 31
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = report.IssuerId,
            DocumentId = report.DocumentId,
            FinancialConceptId = ConceptIds[tag],
            Unit = unit,
            PeriodType = FactPeriodType.Instant,
            PeriodStart = new DateOnly(year, month, day),
            PeriodEnd = new DateOnly(year, month, day),
            Value = millions * 1_000_000m,
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.EsefAnnualReport,
            FiledDate = DateOnly.Parse(report.Filed),
            AccessionNumber = accession ?? report.Accession,
            DimensionsKey = "",
        };

    private static ReportedParts.AnchoredLine Under(Report report, string name, string ifrsTag) =>
        new(report.DocumentId, name, new HashSet<string> { ifrsTag }, new HashSet<string>());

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

    private static FinancialFact[] ElecnorBalances() =>
        [
            Balance(Elecnor, Loans, 2025, 19.32m),
            Balance(Elecnor, OtherBorrowings, 2025, 11.5m),
            Balance(Elecnor, Leases, 2025, 17.072m),
            Balance(Elecnor, CurrentLiabilities, 2025, 2_375.685m),
        ];

    private static FinancialFact[] VolvoCarBalances() =>
        [
            Balance(VolvoCar, Bonds, 2025, 1_500m, unit: "SEK"),
            Balance(VolvoCar, Loans, 2025, 922m, unit: "SEK"),
            Balance(VolvoCar, CurrentLiabilities, 2025, 151_254m, unit: "SEK"),
        ];

    private static List<FinancialFact> Sums(
        IEnumerable<FinancialFact> facts,
        params ReportedParts.AnchoredLine[] lines
    ) => Debt.Parts.Sums([.. facts], TagById, AnchoredReports, lines, Totals, Debt.ConceptId);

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
        AnchoredStandIns.MarkerFor(sum).Should().Be(Debt.Marker);
        AnchoredStandIns.NoteFor(sum).Should().Be(Debt.Note);
    }

    [Fact]
    public void Sums_WoltersKluwerYearWithNoBonds_ReadsTheOneTypeMarkedByType()
    {
        var sums = Sums([
            .. WoltersKluwerBalances(WoltersKluwer2024, 2024),
            .. WoltersKluwerBalances(WoltersKluwer2025, 2024),
            .. WoltersKluwerBalances(WoltersKluwer2025Copy, 2024),
        ]);

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(359_000_000m);
        sum.AccessionNumber.Should().Be(WoltersKluwer2025.Accession);
        AnchoredStandIns.MarkerFor(sum).Should().Be(AnchoredStandIns.ShortTermDebt.Marker);
        AnchoredStandIns.NoteFor(sum).Should().Be(Debt.Note);
    }

    // Made up: the FY2025 report restating 31 December 2024 beside a borrowing line of its own.
    [Fact]
    public void Sums_DateRestatedInALaterReportThatSumsNothing_GivesNone()
    {
        var sums = Sums(
            [
                .. WoltersKluwerBalances(WoltersKluwer2024, 2024),
                .. WoltersKluwerBalances(WoltersKluwer2025, 2024),
            ],
            Under(WoltersKluwer2025, "wolt:ConstructedCurrentBankLoans ", CurrentLiabilities)
        );

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_ReportWithoutAnchors_GivesNone()
    {
        var sums = Sums([
            Balance(WoltersKluwer2023, Bonds, 2022, 700m),
            Balance(WoltersKluwer2023, OtherBorrowings, 2022, 16m),
            Balance(WoltersKluwer2023, Leases, 2022, 69m),
            Balance(WoltersKluwer2023, CurrentLiabilities, 2022, 3_869m),
        ]);

        sums.Should().BeEmpty();
    }

    // Made up: the FY2025 report stored a second time the same day, without anchors, under an accession that sorts
    // after the first.
    private static readonly Report WoltersKluwer2025SameDayCopy = new(
        WoltersKluwer,
        Guid.NewGuid(),
        "9c945d776ac6491287379edb8f3c7c6d",
        "2026-03-18"
    );

    // Made up: the FY2026 report, stored without anchors.
    private static readonly Report WoltersKluwer2026 = new(
        WoltersKluwer,
        Guid.NewGuid(),
        Constructed,
        "2027-03-17"
    );

    [Fact]
    public void Sums_CopyStoredTheSameDayWithoutAnchors_ReadsTheCopyWithAnchors()
    {
        var sums = Sums([
            .. WoltersKluwerBalances(WoltersKluwer2025, 2025),
            .. WoltersKluwerBalances(WoltersKluwer2025SameDayCopy, 2025),
        ]);

        var sum = sums.Should().ContainSingle().Subject;
        sum.Value.Should().Be(721_000_000m);
        sum.AccessionNumber.Should().Be(WoltersKluwer2025.Accession);
    }

    [Fact]
    public void Sums_CopyStatingAnotherFigure_GivesNone()
    {
        var sums = Sums([
            .. WoltersKluwerBalances(WoltersKluwer2025, 2025),
            Balance(WoltersKluwer2025SameDayCopy, Bonds, 2025, 500m),
            Balance(WoltersKluwer2025SameDayCopy, OtherBorrowings, 2025, 222m),
            Balance(WoltersKluwer2025SameDayCopy, Leases, 2025, 57m),
            Balance(WoltersKluwer2025SameDayCopy, CurrentLiabilities, 2025, 4_058m),
        ]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_LaterReportWithoutAnchorsRestatingTheDate_GivesNone()
    {
        var sums = Sums([
            .. WoltersKluwerBalances(WoltersKluwer2025, 2025),
            .. WoltersKluwerBalances(WoltersKluwer2026, 2025),
            Balance(WoltersKluwer2026, Bonds, 2026, 400m),
            Balance(WoltersKluwer2026, OtherBorrowings, 2026, 200m),
        ]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_ElecnorIssuedSecuritiesUnderCurrentLiabilities_GiveNone()
    {
        var sums = Sums(
            ElecnorBalances(),
            Under(
                Elecnor,
                "elecnor:PasivosFinancierosPorEmisionDeObligacionesYOtrosValoresNegociablesCorriente "
                    + "Pasivos Financieros Por Emision De Obligaciones Y Otros Valores Negociables Corriente",
                CurrentLiabilities
            )
        );

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_VolvoCarInterestBearingOtherLiabilities_GiveNone()
    {
        var sums = Sums(
            VolvoCarBalances(),
            Under(
                VolvoCar,
                "vol:OtherCurrentLiabilitiesInterestBearing Other current liabilities, interest-bearing",
                "OtherCurrentLiabilities"
            ),
            Under(
                VolvoCar,
                "vol:OtherCurrentLiabilitiesNonInterestBearing Other current liabilities, non-interest-bearing",
                "OtherCurrentLiabilities"
            )
        );

        sums.Should().BeEmpty();
    }

    // Volvo Car's report without its interest-bearing line: a line named for no debt leaves the sum standing.
    [Fact]
    public void Sums_LineNamedForNoDebtUnderCurrentLiabilities_KeepsTheSum()
    {
        var sums = Sums(
            VolvoCarBalances(),
            Under(
                VolvoCar,
                "vol:OtherCurrentLiabilitiesNonInterestBearing Other current liabilities, non-interest-bearing",
                "OtherCurrentLiabilities"
            )
        );

        sums.Should().ContainSingle().Which.Value.Should().Be(2_422_000_000m);
    }

    // Safran states no type, so two are made up to show its own borrowings line keeps a sum out.
    [Fact]
    public void Sums_SafranBorrowingsOnItsOwnLine_GiveNone()
    {
        var sums = Sums(
            [
                Balance(Safran, OtherFinancialLiabilities, 2025, 174m),
                Balance(Safran, BankLoans, 2025, 100m, Constructed),
                Balance(Safran, OtherBorrowings, 2025, 50m, Constructed),
            ],
            Under(
                Safran,
                "safran:CurrentInterestBearingFinancialLiabilities ",
                CurrentLiabilitiesOtherThanHeldForSale
            )
        );

        sums.Should().BeEmpty();
    }

    // Czerwona Torebka, 31 December 2023: no loans received on either side, beside 13.169M of other current and
    // 0.943M of other non-current financial liabilities, which can hold borrowings. Zero would read as no debt.
    [Fact]
    public void Sums_ZeroLoansBesideOtherFinancialLiabilities_GiveNone()
    {
        FinancialFact Pln(string tag, decimal millions) =>
            Balance(CzerwonaTorebka, tag, 2023, millions, unit: "PLN");

        var shortTerm = Sums([
            Pln(Loans, 0m),
            Pln(OtherFinancialLiabilities, 13.169m),
            Pln(CurrentLiabilities, 29.575m),
        ]);
        var longTerm = LongTermSums([
            Pln(NoncurrentLoans, 0m),
            Pln(OtherNoncurrentFinancialLiabilities, 0.943m),
            Pln(NoncurrentLiabilities, 55.3m),
        ]);

        shortTerm.Should().BeEmpty();
        longTerm.Should().BeEmpty();
    }

    // Protektor, 31 December 2022: 15.791M of current loans beside 2.891M of other current financial liabilities, and
    // no non-current loans under 12.317M of non-current liabilities, so its debt is the 15.791M of current loans.
    [Fact]
    public void Sums_ProtektorWithoutNoncurrentLoans_ReadsZeroLongTermDebt()
    {
        FinancialFact Pln(string tag, decimal millions) =>
            Balance(Protektor, tag, 2022, millions, unit: "PLN");

        var shortTerm = Sums([
            Pln(Loans, 15.791m),
            Pln(OtherFinancialLiabilities, 2.891m),
            Pln(CurrentLiabilities, 42.528m),
        ]);
        var longTerm = LongTermSums([
            Pln(NoncurrentLoans, 0m),
            Pln(NoncurrentLiabilities, 12.317m),
        ]);

        shortTerm.Should().ContainSingle().Which.Value.Should().Be(15_791_000m);
        var zero = longTerm.Should().ContainSingle().Subject;
        zero.Value.Should().Be(0m);
        AnchoredStandIns.MarkerFor(zero).Should().Be(LongTermDebt.Marker);
    }

    [Fact]
    public void Sums_SolariaDebtInstrumentsBesideTheTypes_GiveNone()
    {
        var sums = Sums([
            Balance(Solaria, Bonds, 2025, 149.747m),
            Balance(Solaria, Loans, 2025, 84.643m),
            Balance(Solaria, DebtInstruments, 2025, 252.141m),
            Balance(Solaria, CurrentLiabilities, 2025, 394.423m),
        ]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_AscopiaveSumAboveCurrentFinancialLiabilities_GivesNone()
    {
        var sums = Sums([
            Balance(Ascopiave, Bonds, 2023, 7.708m),
            Balance(Ascopiave, Loans, 2023, 140.642m),
            Balance(Ascopiave, CurrentFinancialLiabilities, 2023, 1.562m),
            Balance(Ascopiave, CurrentLiabilities, 2023, 246.094m),
        ]);

        sums.Should().BeEmpty();
    }

    [Fact]
    public void Sums_ReportAnchoringACompanyLineToAType_GivesNone()
    {
        var sums = Sums(
            WoltersKluwerBalances(WoltersKluwer2025, 2025),
            Under(WoltersKluwer2025, "wolt:ConstructedCommercialPaper ", OtherBorrowings)
        );

        sums.Should().BeEmpty();
    }

    // H&M, 30 November 2025: 2,345M of current loans received under 61,603M of current liabilities, and no other
    // current borrowing type. A year earlier it states no current loans, so its 14,117M of debt is all non-current.
    [Fact]
    public void Sums_HmCurrentLoansAlone_ReadThemAsShortTermDebt()
    {
        var sums = Sums([
            Balance(HM, Loans, 2025, 2_345m, unit: "SEK", month: 11, day: 30),
            Balance(HM, CurrentLiabilities, 2025, 61_603m, unit: "SEK", month: 11, day: 30),
            Balance(HM, Loans, 2024, 0m, unit: "SEK", month: 11, day: 30),
            Balance(HM, CurrentLiabilities, 2024, 66_650m, unit: "SEK", month: 11, day: 30),
        ]);

        var values = sums.OrderBy(sum => sum.PeriodEnd).Select(sum => sum.Value);
        values.Should().Equal(0m, 2_345_000_000m);
        var latest = sums.MaxBy(sum => sum.PeriodEnd);
        latest.PeriodEnd.Should().Be(new DateOnly(2025, 11, 30));
        latest.AccessionNumber.Should().Be(HM.Accession);
        AnchoredStandIns.MarkerFor(latest).Should().Be(Debt.Marker);
    }

    // Copel, 31 December 2024: loans received on Form 20-F, beside debentures it states only on lines of its own. A
    // filing without anchors cannot show the loans are all of its borrowings.
    [Fact]
    public void Sums_CopelLoansOnForm20F_GiveNone()
    {
        FinancialFact TwentyF(string tag, decimal millions)
        {
            var fact = Balance(Copel, tag, 2024, millions, unit: "BRL");
            fact.Form = DocumentType.TwentyF;
            return fact;
        }

        var shortTerm = Sums([TwentyF(Loans, 1_231.205m), TwentyF(CurrentLiabilities, 10_342.38m)]);
        var longTerm = LongTermSums([
            TwentyF(NoncurrentLoans, 3_387.589m),
            TwentyF(NoncurrentLiabilities, 21_404.841m),
        ]);

        shortTerm.Should().BeEmpty();
        longTerm.Should().BeEmpty();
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

    [Theory]
    [InlineData(
        "elecnor:PasivosFinancierosPorEmisionDeObligacionesYOtrosValoresNegociablesCorriente Pasivos Financieros"
    )]
    [InlineData(
        "col:CurrentLoansReceivedAndCurrentPortionOfNonCurrentLoansReceivedAndOther Current loans received"
    )]
    [InlineData("ohla:TotalBonosACortoPlazo Total Bonos A Corto Plazo")]
    [InlineData(
        "ohla:TotalDeudasConEntidadesDeCreditoACortoPlazo Total deudas con entidades de credito a corto plazo"
    )]
    [InlineData(
        "vol:OtherCurrentLiabilitiesInterestBearing Other current liabilities, interest-bearing"
    )]
    [InlineData("safran:CurrentInterestBearingFinancialLiabilities ")]
    [InlineData("hav:CurrentConstructionLoans ")]
    [InlineData("re:CurrentDollarNotes ")]
    public void IsDebtName_LineNamedForBorrowedMoney_IsTrue(string name)
    {
        ReportedParts.IsDebtName(name).Should().BeTrue();
    }

    [Theory]
    [InlineData(
        "vol:OtherCurrentLiabilitiesNonInterestBearing Other current liabilities, non-interest-bearing"
    )]
    [InlineData(
        "nib:CurrentLiabilitiesRelatedToAcquisitions Current liabilities related to acquisitions"
    )]
    [InlineData(
        "ayvens:Currentotherprovisionsandinsurancecontractsissuedthatareliabilities Current Other Provisions And Insurance"
    )]
    [InlineData(
        "asmodee:CurrentDeferredAndContingentConsiderations CurrentDeferredAndContingentConsiderations"
    )]
    [InlineData("panoro:OilRevenueAdvances Oil revenue advances")]
    [InlineData(
        "ucb:OtherCurrentFinancialLiabilitiesAndCurrentDerivativeFinancialLiabilities Other current financial"
    )]
    public void IsDebtName_LineNamedForNoDebt_IsFalse(string name)
    {
        ReportedParts.IsDebtName(name).Should().BeFalse();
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

    private static readonly AnchoredStandIn LongTermDebt = AnchoredStandIns.LongTermDebt;

    private static readonly string[] LongTermTotals = FinancialConceptAliases.TryResolve(
        LongTermDebt.Alias,
        out var longTermFamily
    )
        ? [.. longTermFamily.Where(r => r.Taxonomy == FactTaxonomy.IfrsFull).Select(r => r.Tag)]
        : [];

    private static List<FinancialFact> LongTermSums(
        IEnumerable<FinancialFact> facts,
        params ReportedParts.AnchoredLine[] lines
    ) =>
        LongTermDebt.Parts.Sums(
            [.. facts],
            TagById,
            AnchoredReports,
            lines,
            LongTermTotals,
            LongTermDebt.ConceptId
        );

    // Merlin Properties, 31 December 2025: 2,532.309 of non-current bonds and 1,573.449 of non-current loans under
    // 5,018.414 of non-current liabilities. The alias read the loans alone, so total debt showed 2,440 against 4,972.
    private static FinancialFact[] MerlinBalances() =>
        [
            Balance(Merlin, NoncurrentBonds, 2025, 2_532.309m),
            Balance(Merlin, NoncurrentLoans, 2025, 1_573.449m),
            Balance(Merlin, NoncurrentLiabilities, 2025, 5_018.414m),
        ];

    [Fact]
    public void Sums_MerlinNoncurrentBondsBesideItsLoans_ReadsBothAsLongTermDebt()
    {
        var sum = LongTermSums(MerlinBalances()).Should().ContainSingle().Subject;

        sum.Value.Should().Be(4_105_758_000m);
        sum.FinancialConceptId.Should().Be(LongTermDebt.ConceptId);
        sum.DocumentId.Should().Be(Merlin.DocumentId);
    }

    // Balfour Beatty, 31 December 2025: 567 of non-current loans and 153 of other non-current borrowings, which the
    // alias left out.
    [Fact]
    public void Sums_BalfourBeattyOtherNoncurrentBorrowingsBesideItsLoans_ReadsBothAsLongTermDebt()
    {
        var sums = LongTermSums([
            Balance(BalfourBeatty, NoncurrentLoans, 2025, 567m, unit: "GBP"),
            Balance(BalfourBeatty, NoncurrentOtherBorrowings, 2025, 153m, unit: "GBP"),
            Balance(BalfourBeatty, NoncurrentLiabilities, 2025, 1_473m, unit: "GBP"),
        ]);

        sums.Should().ContainSingle().Which.Value.Should().Be(720_000_000m);
    }

    // H&M, 30 November 2025: 18,330M of non-current loans received under 65,723M of non-current liabilities, and no
    // other non-current borrowing type (14,117M under 67,353M a year earlier).
    [Fact]
    public void Sums_HmNoncurrentLoansAlone_ReadThemAsLongTermDebt()
    {
        var sums = LongTermSums([
            Balance(HM, NoncurrentLoans, 2025, 18_330m, unit: "SEK", month: 11, day: 30),
            Balance(HM, NoncurrentLiabilities, 2025, 65_723m, unit: "SEK", month: 11, day: 30),
            Balance(HM, NoncurrentLoans, 2024, 14_117m, unit: "SEK", month: 11, day: 30),
            Balance(HM, NoncurrentLiabilities, 2024, 67_353m, unit: "SEK", month: 11, day: 30),
        ]);

        var values = sums.OrderBy(sum => sum.PeriodEnd).Select(sum => sum.Value);
        values.Should().Equal(14_117_000_000m, 18_330_000_000m);
    }

    // Made up: a non-current line of Merlin's own named for debt holds borrowings the types miss.
    [Fact]
    public void Sums_NoncurrentDebtLineOfTheCompanysOwn_GivesNoLongTermDebt()
    {
        var sums = LongTermSums(
            MerlinBalances(),
            Under(Merlin, "mer:NoncurrentGreenBonds Non-current green bonds", NoncurrentLiabilities)
        );

        sums.Should().BeEmpty();
    }

    // Made up: a current line named for debt says nothing about the non-current balance.
    [Fact]
    public void Sums_CurrentDebtLineOfTheCompanysOwn_KeepsLongTermDebt()
    {
        var sums = LongTermSums(
            MerlinBalances(),
            Under(Merlin, "mer:CurrentGreenBonds Current green bonds", CurrentLiabilities)
        );

        sums.Should().ContainSingle().Which.Value.Should().Be(4_105_758_000m);
    }
}
