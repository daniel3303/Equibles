using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The aliases that read a labelled stand-in in the years they state nothing (<see cref="AnchoredStandIn"/>). A new
/// entry in <see cref="All"/> reaches every fact tool, statement, comparison and web table that reads its alias.
/// </summary>
public static class AnchoredStandIns
{
    /// <summary>
    /// Capital expenditures that include intangible assets, for a company that reports no property, plant and
    /// equipment purchases on their own.
    /// </summary>
    public static readonly AnchoredStandIn CapitalExpenditures = new(
        Alias: "capital-expenditures",
        ConceptId: new Guid("b8e41f6a-2d7c-4c93-a5e0-6f1d9c3b7a28"),
        PeriodType: FactPeriodType.Duration,
        WiderIfrsTag: "PurchaseOfPropertyPlantAndEquipmentIntangibleAssetsOtherThanGoodwillInvestmentPropertyAndOtherNoncurrentAssets",
        NarrowerIfrsTag: "PurchaseOfPropertyPlantAndEquipmentClassifiedAsInvestingActivities",
        CombinedIfrsTag: "PurchaseOfPropertyPlantAndEquipmentIntangibleAssetsOtherThanGoodwillInvestmentPropertyAndOtherNoncurrentAssets",
        // A purchases line states payments, and companies tag their outflows with either sign.
        ReadsSize: true,
        Note: "Capital expenditures include purchases of intangible assets where the company reports no "
            + "property, plant and equipment purchases on their own.",
        Marker: "(incl. intangibles)",
        Basis: "Includes intangibles",
        Describes: "capital expenditures that include intangible assets",
        Symbol: "n"
    );

    /// <summary>
    /// Shares outstanding that the company stated on a fiscal period end outside its tagged figures, in its own share
    /// capital notice or the text of its report for that period, net of treasury shares, for a company whose reports
    /// tag no outstanding count. It reads no anchors: a host supplies the figures through its own source.
    /// </summary>
    public static readonly AnchoredStandIn SharesOutstanding = new(
        Alias: "shares-outstanding",
        ConceptId: new Guid("65ff6b87-a3f2-4c43-ac61-a110a323a613"),
        PeriodType: FactPeriodType.Instant,
        WiderIfrsTag: null,
        NarrowerIfrsTag: null,
        CombinedIfrsTag: null,
        ReadsSize: false,
        Note: "Shares outstanding come from the company's own share capital notice dated on the period end, or from "
            + "the text of its report for that period: issued shares less treasury shares.",
        Marker: "(from the company's notice or report)",
        Basis: "From the company's notice or report",
        Describes: "shares outstanding taken from the company's share capital notice or report text",
        Symbol: "c"
    );

    /// <summary>
    /// Short-term debt totalled from the current borrowings a company states by type, such as bonds and bank loans, for
    /// a company that states no total. Leases stay out of the types, as the alias's own lines leave them out; the note
    /// says so of the types alone, since a stated total beside them may hold leases (Wolters Kluwer's long-term
    /// borrowings, 31 December 2024: 3,663M with 179M of leases). The label says "by type", never "sum": a company may
    /// state a balance on one type beside zero on the others (Wolters Kluwer, 31 December 2024: 359M of other
    /// borrowings and no bonds), and that figure is the one line it states. It also says the figure may be incomplete,
    /// as the types need not cover every borrowing the company holds.
    /// </summary>
    public static readonly AnchoredStandIn ShortTermDebt = new(
        Alias: "short-term-debt",
        ConceptId: new Guid("e2a9c4d7-58b1-4f3e-9c06-7d1b3a8e5f42"),
        PeriodType: FactPeriodType.Instant,
        WiderIfrsTag: null,
        NarrowerIfrsTag: null,
        CombinedIfrsTag: null,
        ReadsSize: false,
        Note: "Short-term debt is the total of the current borrowings the company reports by type, such as bonds and "
            + "bank loans, or on its own balance-sheet lines, where it states no total; they leave out lease "
            + "liabilities. The total may be incomplete: the company may hold borrowings it reports under no type.",
        Marker: "(by type, may be incomplete)",
        Basis: "Borrowings reported by type, may be incomplete",
        Describes: "short-term debt totalled from the current borrowings the company reports by type, which may be "
            + "incomplete",
        Symbol: "b"
    )
    {
        Parts = new ReportedParts(
            [
                Bonds,
                CommercialPapers,
                Notes,
                Loans,
                BankLoans,
                SecuredBankLoans,
                UnsecuredBankLoans,
                Other,
            ],
            // Bank loans are loans received, and secured or unsecured bank loans are bank loans.
            [
                (Loans, BankLoans),
                (Loans, SecuredBankLoans),
                (Loans, UnsecuredBankLoans),
                (BankLoans, SecuredBankLoans),
                (BankLoans, UnsecuredBankLoans),
            ],
            // Current financial liabilities include the borrowings, as current liabilities do.
            CeilingIfrsTags: ["CurrentLiabilities", "CurrentFinancialLiabilities"],
            // Debt securities stated beside the types are a borrowing outside them (Solaria, 2025: 252.1M beside a
            // 234.4M sum of loans).
            RefusingIfrsTags: ["CurrentDebtInstrumentsIssued"],
            WiderLiabilityTags: ReportedParts.CurrentWiderLiabilityTags,
            // Other current financial liabilities can hold borrowings (Schneider, 31 December 2025: 2,859M of them),
            // so zero type lines beside a balance there prove no absence of short-term debt.
            ZeroRefusingIfrsTags: ["OtherCurrentFinancialLiabilities"]
        )
        {
            // A balance sheet whose current liabilities add up to its own borrowing lines proves them complete
            // (Elior, 30 September 2025: one line of 478M).
            CalculationParentIfrsTags = ReportedParts.CurrentCalculationParentTags,
            CalculationDebtIfrsTags = ["BankOverdraftsClassifiedAsCashEquivalents"],
        },
    };

    /// <summary>
    /// Long-term debt totalled from the non-current borrowings a company states by type, such as bonds and bank loans,
    /// for a company that states no total, under the same rule as <see cref="ShortTermDebt"/>. The loans line is not
    /// one of the alias's own lines: a company may state its bonds beside it (Merlin Properties, 31 December 2025:
    /// 2,532.3M of bonds and 1,573.4M of loans, 4,105.8M), so the loans count as one type, alone only where a report
    /// with anchors states no other (H&amp;M, 30 November 2025: 18,330M).
    /// </summary>
    public static readonly AnchoredStandIn LongTermDebt = new(
        Alias: "long-term-debt",
        ConceptId: new Guid("5c3e8a1f-7b2d-4e96-a4c0-2f8d6b1e9a37"),
        PeriodType: FactPeriodType.Instant,
        WiderIfrsTag: null,
        NarrowerIfrsTag: null,
        CombinedIfrsTag: null,
        ReadsSize: false,
        Note: "Long-term debt is the total of the non-current borrowings the company reports by type, such as bonds "
            + "and bank loans, where it states no total; the types leave out lease liabilities. The total may be "
            + "incomplete: the company may hold borrowings it reports under no type.",
        Marker: "(by type, may be incomplete)",
        Basis: "Borrowings reported by type, may be incomplete",
        Describes: "long-term debt totalled from the non-current borrowings the company reports by type, which may be "
            + "incomplete",
        Symbol: "b"
    )
    {
        Parts = new ReportedParts(
            [
                NoncurrentBonds,
                NoncurrentCommercialPapers,
                NoncurrentNotes,
                NoncurrentLoans,
                NoncurrentBankLoans,
                NoncurrentSecuredBankLoans,
                NoncurrentUnsecuredBankLoans,
                OtherNoncurrent,
            ],
            [
                (NoncurrentLoans, NoncurrentBankLoans),
                (NoncurrentLoans, NoncurrentSecuredBankLoans),
                (NoncurrentLoans, NoncurrentUnsecuredBankLoans),
                (NoncurrentBankLoans, NoncurrentSecuredBankLoans),
                (NoncurrentBankLoans, NoncurrentUnsecuredBankLoans),
            ],
            CeilingIfrsTags: ["NoncurrentLiabilities", "NoncurrentFinancialLiabilities"],
            RefusingIfrsTags: ["NoncurrentDebtInstrumentsIssued"],
            WiderLiabilityTags: ReportedParts.NoncurrentWiderLiabilityTags,
            ZeroRefusingIfrsTags: ["OtherNoncurrentFinancialLiabilities"]
        ),
    };

    /// <summary>True for a definition that totals borrowings a company states by type.</summary>
    public static bool IsBorrowingsByType(AnchoredStandIn standIn) =>
        standIn == ShortTermDebt || standIn == LongTermDebt;

    private const string Bonds = "CurrentBondsIssuedAndCurrentPortionOfNoncurrentBondsIssued";

    private const string CommercialPapers =
        "CurrentCommercialPapersIssuedAndCurrentPortionOfNoncurrentCommercialPapersIssued";

    private const string Notes =
        "CurrentNotesAndDebenturesIssuedAndCurrentPortionOfNoncurrentNotesAndDebenturesIssued";

    private const string Loans = "CurrentLoansReceivedAndCurrentPortionOfNoncurrentLoansReceived";

    private const string BankLoans =
        "CurrentBankLoansReceivedAndCurrentPortionOfNoncurrentBankLoansReceived";

    private const string SecuredBankLoans =
        "CurrentSecuredBankLoansReceivedAndCurrentPortionOfNoncurrentSecuredBankLoansReceived";

    private const string UnsecuredBankLoans =
        "CurrentUnsecuredBankLoansReceivedAndCurrentPortionOfNoncurrentUnsecuredBankLoansReceived";

    private const string Other =
        "OtherCurrentBorrowingsAndCurrentPortionOfOtherNoncurrentBorrowings";

    private const string NoncurrentBonds = "NoncurrentPortionOfNoncurrentBondsIssued";

    private const string NoncurrentCommercialPapers =
        "NoncurrentPortionOfNoncurrentCommercialPapersIssued";

    private const string NoncurrentNotes = "NoncurrentPortionOfNoncurrentNotesAndDebenturesIssued";

    private const string NoncurrentLoans = "NoncurrentPortionOfNoncurrentLoansReceived";

    private const string NoncurrentBankLoans = "NoncurrentPortionOfNoncurrentBankLoansReceived";

    private const string NoncurrentSecuredBankLoans =
        "NoncurrentPortionOfNoncurrentSecuredBankLoansReceived";

    private const string NoncurrentUnsecuredBankLoans =
        "NoncurrentPortionOfNoncurrentUnsecuredBankLoansReceived";

    private const string OtherNoncurrent = "NoncurrentPortionOfOtherNoncurrentBorrowings";

    public static readonly IReadOnlyList<AnchoredStandIn> All =
    [
        CapitalExpenditures,
        SharesOutstanding,
        ShortTermDebt,
        LongTermDebt,
    ];

    /// <summary>The definition whose alias chain is <paramref name="concepts"/>, or null.</summary>
    public static AnchoredStandIn For(IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts) =>
        All.FirstOrDefault(standIn => standIn.IsFamily(concepts));

    /// <summary>The definition <paramref name="fact"/> stands in for, or null for a stated figure.</summary>
    public static AnchoredStandIn Of(FinancialFact fact) =>
        All.FirstOrDefault(standIn => standIn.IsStandIn(fact));

    /// <summary>True for any definition's stand-in.</summary>
    public static bool IsStandIn(FinancialFact fact) => Of(fact) != null;

    /// <summary>The note a reader says beside a stand-in, or null for a stated figure.</summary>
    public static string NoteFor(FinancialFact fact) => Of(fact)?.Note;

    /// <summary>The mark a table puts on a stand-in's row, or null for a stated figure.</summary>
    public static string MarkerFor(FinancialFact fact) => Of(fact)?.Marker;
}
