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
    /// Capital expenditures a company tags as payments for capital improvements, where the filing's cash-flow statement
    /// presents them as its one line of capital expenditures: Gartner's "Additions to property, equipment and leasehold
    /// improvements" (FY2025: 115.142M). The tag alone is often a part, as a property company states its recurring
    /// improvements beside what it buys and builds, so any other such line refuses it
    /// (<see cref="PresentedLineMeasure.CapitalExpenditures"/>).
    /// </summary>
    public static readonly AnchoredStandIn CapitalImprovements = new(
        Alias: "capital-expenditures",
        ConceptId: new Guid("4e7b0d93-c1a6-4825-9f3e-0b6a8d25c71f"),
        PeriodType: FactPeriodType.Duration,
        WiderIfrsTag: null,
        NarrowerIfrsTag: null,
        CombinedIfrsTag: null,
        // A purchases line states payments, and companies tag their outflows with either sign.
        ReadsSize: true,
        Note: "Capital expenditures are the company's own cash-flow line, which it tags as payments for capital "
            + "improvements, where it reports no line tagged as property, plant and equipment purchases.",
        Marker: "(capital improvements)",
        Basis: "Tagged as capital improvements",
        Describes: "capital expenditures tagged as payments for capital improvements",
        Symbol: "m"
    )
    {
        Presented = new PresentedLine(
            ReportedStatementKind.CashFlow,
            ["PaymentsForCapitalImprovements"],
            PresentedLineMeasure.CapitalExpenditures
        ),
    };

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
            CashOverdraftIfrsTags = ["BankOverdraftsClassifiedAsCashEquivalents"],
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

    /// <summary>
    /// Interest expense under the newer us-gaap tags for interest on debt, where the filing's income statement
    /// presents the tag as its interest line (<see cref="PresentedLine"/>): Chevron tags only
    /// <c>InterestExpenseDebt</c>, its "Interest and debt expense" row (FY2025: 1,217M). It is the company's own line,
    /// so it reads unmarked; a filing that states other interest beside it, such as Walmart's finance-lease interest,
    /// gives nothing.
    /// </summary>
    public static readonly AnchoredStandIn InterestExpense = new(
        Alias: "interest-expense",
        ConceptId: new Guid("36954700-56b9-4ec6-b41d-870d389bf40f"),
        PeriodType: FactPeriodType.Duration,
        WiderIfrsTag: null,
        NarrowerIfrsTag: null,
        CombinedIfrsTag: null,
        ReadsSize: false,
        Note: null,
        Marker: null,
        Basis: null,
        Describes: null,
        Symbol: null
    )
    {
        Presented = new PresentedLine(
            ReportedStatementKind.Income,
            ["InterestAndDebtExpense", "InterestExpenseDebt"],
            PresentedLineMeasure.InterestExpense
        ),
    };

    /// <summary>
    /// Property, plant and equipment that includes finance lease right-of-use assets, where the filing's balance sheet
    /// presents the combined tag as its property line: Chevron (31 December 2025: 219,729M) and Alphabet (246,597M)
    /// moved their net property line to it.
    /// </summary>
    public static readonly AnchoredStandIn PropertyPlantAndEquipment = new(
        Alias: "property-plant-and-equipment",
        ConceptId: new Guid("f5977317-540e-4919-88df-4701f10b0046"),
        PeriodType: FactPeriodType.Instant,
        WiderIfrsTag: null,
        NarrowerIfrsTag: null,
        CombinedIfrsTag: null,
        ReadsSize: false,
        Note: "Property, plant and equipment includes finance lease right-of-use assets where the company's balance "
            + "sheet states them in one line with its property, plant and equipment.",
        Marker: "(incl. finance leases)",
        Basis: "Includes finance lease assets",
        Describes: "property, plant and equipment that includes finance lease right-of-use assets",
        Symbol: "f"
    )
    {
        Presented = new PresentedLine(
            ReportedStatementKind.BalanceSheet,
            [
                "PropertyPlantAndEquipmentAndFinanceLeaseRightOfUseAssetAfterAccumulatedDepreciationAndAmortization",
            ],
            PresentedLineMeasure.PropertyPlantAndEquipment
        ),
    };

    /// <summary>
    /// Accounts receivable under the us-gaap tag that does not say when they fall due, where the filing's balance sheet
    /// presents it as its receivables line (<see cref="PresentedLine"/>): Evercore, Houlihan Lokey and Trinity
    /// Industries tag only <c>AccountsReceivableNet</c>. It is the company's own accounts receivable, so it reads
    /// unmarked. The tag never joins the alias's chain, because beside the chain's own tags it is often a note's figure
    /// that differs from the balance sheet's.
    /// </summary>
    public static readonly AnchoredStandIn AccountsReceivable = new(
        Alias: "accounts-receivable",
        ConceptId: new Guid("6425e155-7d0f-4860-a4c8-965c6431792d"),
        PeriodType: FactPeriodType.Instant,
        WiderIfrsTag: null,
        NarrowerIfrsTag: null,
        CombinedIfrsTag: null,
        ReadsSize: false,
        Note: null,
        Marker: null,
        Basis: null,
        Describes: null,
        Symbol: null
    )
    {
        Presented = new PresentedLine(
            ReportedStatementKind.BalanceSheet,
            [PresentedLine.AccountsReceivableNet],
            PresentedLineMeasure.AccountsReceivable
        ),
    };

    /// <summary>
    /// Accounts receivable under a us-gaap tag that combines them with notes, loans or other receivables, where the
    /// filing's balance sheet presents it as its receivables line: Stanley Black &amp; Decker's "Accounts and notes
    /// receivable, net". Pentair files a plain "Accounts receivable, net" under such a tag, so the label only says what
    /// the line may include.
    /// </summary>
    public static readonly AnchoredStandIn CombinedReceivables = new(
        Alias: "accounts-receivable",
        ConceptId: new Guid("a9bbcd34-6752-4229-a400-0557ea911bc7"),
        PeriodType: FactPeriodType.Instant,
        WiderIfrsTag: null,
        NarrowerIfrsTag: null,
        CombinedIfrsTag: null,
        ReadsSize: false,
        Note: "Accounts receivable may include notes or other receivables where the company files its balance sheet "
            + "line under a tag that combines them.",
        Marker: "(may include notes or other receivables)",
        Basis: "May include notes or other receivables",
        Describes: "accounts receivable that may include notes or other receivables",
        Symbol: "r"
    )
    {
        Presented = new PresentedLine(
            ReportedStatementKind.BalanceSheet,
            [
                "AccountsNotesAndLoansReceivableNetCurrent",
                "AccountsAndOtherReceivablesNetCurrent",
                "AccountsAndNotesReceivableNet",
            ],
            PresentedLineMeasure.AccountsReceivable
        ),
    };

    /// <summary>
    /// Short-term debt that includes finance lease obligations, where the filing's balance sheet presents the combined
    /// tag as its one current debt line: Marriott's current maturities (31 December 2025: 1,209M), under the same rules
    /// as <see cref="LongTermDebtWithLeases"/>. On a date the filer reclassifies current debt as long-term, the alias
    /// reads the lines the balance sheet presents over a note total that still holds the reclassified debt, so
    /// short-term and long-term debt never count it twice (<see cref="AnchoredStandIn.ReclassifiedTag"/>).
    /// </summary>
    public static readonly AnchoredStandIn ShortTermDebtWithLeases = new(
        Alias: "short-term-debt",
        ConceptId: new Guid("3a9cc793-8f4c-4a14-8ff0-349cf14ae900"),
        PeriodType: FactPeriodType.Instant,
        WiderIfrsTag: null,
        NarrowerIfrsTag: null,
        CombinedIfrsTag: null,
        ReadsSize: false,
        Note: "Short-term debt includes finance lease obligations where the company's balance sheet states them in one "
            + "line with the debt due within a year.",
        Marker: "(incl. finance leases)",
        Basis: "Includes finance lease obligations",
        Describes: "short-term debt that includes finance lease obligations",
        Symbol: "l"
    )
    {
        ReclassifiedTag = "ShortTermDebtRefinancedAmount",
        Presented = new PresentedLine(
            ReportedStatementKind.BalanceSheet,
            ["LongTermDebtAndCapitalLeaseObligationsCurrent"],
            PresentedLineMeasure.CurrentDebt
        )
        {
            RefusingEqualTags = ["OperatingLeaseLiabilityCurrent", "OperatingLeaseLiability"],
            LeaseTags = ("OperatingLeaseLiabilityCurrent", "FinanceLeaseLiabilityCurrent"),
        },
        DebtSection = BalanceSheetDebtSection.Current,
        FinanceLeaseTags =
        [
            "FinanceLeaseLiabilityCurrent",
            "CapitalLeaseObligationsCurrent",
            "FinanceLeaseLiability",
            "CapitalLeaseObligations",
        ],
    };

    /// <summary>
    /// Long-term debt that includes finance lease obligations, where the filing's balance sheet presents the combined
    /// tag as its one non-current debt line: Chevron's long-term debt (31 December 2025: 39,781M) and GE Vernova's
    /// long-term borrowings, most of them leases. A figure within the statement's rounding of the filer's operating
    /// lease liability on the same date is that liability, never debt. The alias's own figures leave where they are
    /// below zero, where the balance sheet reads the debt a reclassification date moves (paired with
    /// <see cref="ShortTermDebtWithLeases"/>), and where they are a part of the debt tagged as the whole; a date then
    /// reads the next rung, else the balance sheet's line, as <see cref="VacatedDebtDate"/> allows.
    /// </summary>
    public static readonly AnchoredStandIn LongTermDebtWithLeases = new(
        Alias: "long-term-debt",
        ConceptId: new Guid("c2ad9748-ef65-45e6-a916-48d5ef33fba9"),
        PeriodType: FactPeriodType.Instant,
        WiderIfrsTag: null,
        NarrowerIfrsTag: null,
        CombinedIfrsTag: null,
        ReadsSize: false,
        Note: "Long-term debt includes finance lease obligations where the company's balance sheet states them in one "
            + "line with its long-term debt.",
        Marker: "(incl. finance leases)",
        Basis: "Includes finance lease obligations",
        Describes: "long-term debt that includes finance lease obligations",
        Symbol: "l"
    )
    {
        Presented = new PresentedLine(
            ReportedStatementKind.BalanceSheet,
            [
                "LongTermDebtAndCapitalLeaseObligations",
                "LongTermDebtAndCapitalLeaseObligationsIncludingCurrentMaturities",
            ],
            PresentedLineMeasure.NoncurrentDebt
        )
        {
            RefusingEqualTags = ["OperatingLeaseLiabilityNoncurrent", "OperatingLeaseLiability"],
        },
        DebtSection = BalanceSheetDebtSection.Noncurrent,
        PairedReclassification = ShortTermDebtWithLeases,
        // Non-current figures first, as the line holds only non-current leases; a total that also holds the current
        // part is larger, so it can only spare a figure, never drop one wrongly.
        FinanceLeaseTags =
        [
            "FinanceLeaseLiabilityNoncurrent",
            "CapitalLeaseObligationsNoncurrent",
            "FinanceLeaseLiability",
            "CapitalLeaseObligations",
        ],
    };

    /// <summary>
    /// Dividends paid without what subsidiaries paid their minorities, where a filing splits its total between the two.
    /// It stands in with nothing: the parent's line is the alias's own, so its figures carry no mark.
    /// </summary>
    public static readonly AnchoredStandIn ParentsDividends = new(
        Alias: "dividends-paid",
        ConceptId: new Guid("2f6c1b84-9e35-4d7a-8c02-b7d51e90a4c6"),
        PeriodType: FactPeriodType.Duration,
        WiderIfrsTag: null,
        NarrowerIfrsTag: null,
        CombinedIfrsTag: null,
        ReadsSize: true,
        Note: null,
        Marker: null,
        Basis: null,
        Describes: null,
        Symbol: null
    )
    {
        Split = new OwnersSplit(
            TotalTag: "DividendsPaidClassifiedAsFinancingActivities",
            ParentTag: "DividendsPaidToEquityHoldersOfParentClassifiedAsFinancingActivities",
            MinoritiesTag: "DividendsPaidToNoncontrollingInterestsClassifiedAsFinancingActivities"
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

    /// <summary>True for a definition whose figures include finance leases.</summary>
    public static bool IncludesFinanceLeases(AnchoredStandIn standIn) =>
        standIn == PropertyPlantAndEquipment
        || standIn == LongTermDebtWithLeases
        || standIn == ShortTermDebtWithLeases;

    /// <summary>
    /// Every definition, in the order a reader folds an alias's: a later one fills only what the earlier ones leave.
    /// </summary>
    public static readonly IReadOnlyList<AnchoredStandIn> All =
    [
        CapitalExpenditures,
        SharesOutstanding,
        ShortTermDebt,
        LongTermDebt,
        InterestExpense,
        PropertyPlantAndEquipment,
        LongTermDebtWithLeases,
        ShortTermDebtWithLeases,
        CapitalImprovements,
        ParentsDividends,
        AccountsReceivable,
        CombinedReceivables,
    ];

    /// <summary>
    /// The definitions whose alias chain is <paramref name="concepts"/>, in fold order; a reader folds each in turn.
    /// </summary>
    public static IReadOnlyList<AnchoredStandIn> ForAll(
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts
    ) => All.Where(standIn => standIn.IsFamily(concepts)).ToList();

    /// <summary>The definition <paramref name="fact"/> stands in for, or null for a stated figure.</summary>
    public static AnchoredStandIn Of(FinancialFact fact) =>
        All.FirstOrDefault(standIn => standIn.IsStandIn(fact));

    /// <summary>
    /// The definition that marks <paramref name="fact"/>, or null for a stated figure or an unmarked stand-in
    /// (<see cref="AnchoredStandIn.IsLabelled"/>).
    /// </summary>
    public static AnchoredStandIn LabelOf(FinancialFact fact) =>
        Of(fact) is { IsLabelled: true } standIn ? standIn : null;

    /// <summary>True for any definition's stand-in.</summary>
    public static bool IsStandIn(FinancialFact fact) => Of(fact) != null;

    /// <summary>The note a reader says beside a stand-in; null for a stated figure or an unmarked stand-in.</summary>
    public static string NoteFor(FinancialFact fact) => Of(fact)?.Note;

    /// <summary>The mark a table puts on a stand-in's row; null for a stated figure or an unmarked one.</summary>
    public static string MarkerFor(FinancialFact fact) => Of(fact)?.Marker;
}
