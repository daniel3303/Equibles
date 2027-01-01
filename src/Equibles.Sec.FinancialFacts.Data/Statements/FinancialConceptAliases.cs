using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Maps a friendly concept name (e.g. <c>"revenue"</c>, <c>"net-income"</c>) to
/// the ordered set of XBRL (taxonomy, tag) pairs that express it. Shared by the
/// FinancialFacts MCP tools so callers need not know SEC tag names, and by
/// <see cref="FinancialStatementConcepts"/> so every statement line resolves the
/// same tag variants everywhere. A single alias can map to several tags because
/// companies switch concepts over time (e.g. <c>Revenues</c> →
/// <c>RevenueFromContractWithCustomerExcludingAssessedTax</c> after ASC 606) or
/// report a narrower variant (ADBE files R&amp;D under the software-specific
/// tag); callers query the union and pick per period in declaration order —
/// earlier tags are the broader/preferred measure, later ones only fill
/// periods the preferred tags lack.
/// </summary>
public static class FinancialConceptAliases
{
    public sealed class ConceptRef
    {
        public ConceptRef(FactTaxonomy taxonomy, string tag)
        {
            Taxonomy = taxonomy;
            Tag = tag;
        }

        public FactTaxonomy Taxonomy { get; }

        public string Tag { get; }
    }

    static FinancialConceptAliases()
    {
        // These are direct balances only. In particular, issued shares include treasury stock
        // and must never supply shares outstanding or a valuation based on them.
        foreach (var line in RegulatorBalances.Aliases)
        {
            Map.Add(line.Key, [.. line.Select(tag => new ConceptRef(FactTaxonomy.Custom, tag))]);
            InstantAliases.Add(line.Key);
        }
    }

    private static ConceptRef G(string tag) => new(FactTaxonomy.UsGaap, tag);

    private static ConceptRef I(string tag) => new(FactTaxonomy.IfrsFull, tag);

    private static readonly Dictionary<string, IReadOnlyList<ConceptRef>> Map = new()
    {
        // ── Income statement ────────────────────────────────────────────────
        ["revenue"] =
        [
            G("Revenues"),
            // Financial-sector headline top line ("Total net revenue"): banks and
            // fintechs report interest income OUTSIDE the ASC 606 contract tags,
            // so for a filer without Revenues the contract tag is only the FEE
            // slice (SoFi FY2025: contract revenue $0.62B vs total net revenue
            // $3.61B — the chart understated revenue ~6x). Placed after Revenues
            // (filers tagging both keep their current series) and before the
            // contract tags (fee revenue must never outrank the headline).
            // Nonfinancial filers never tag it, so they are unaffected.
            G("RevenuesNetOfInterestExpense"),
            // Utilities' income-statement "Operating revenues" total (DTE, XEL, NEE);
            // their contract tags omit alternative-revenue and derivative lines of either
            // sign (NEE FY2022: 20,956 total net of derivative losses vs ~23,000 contract).
            // After Revenues because some filers tag a small slice here beside Revenues.
            G("RegulatedAndUnregulatedOperatingRevenue"),
            G("RevenueFromContractWithCustomerExcludingAssessedTax"),
            // Some filers (REITs like ARE) tag their total-revenue line with the
            // assessed-tax-inclusive ASC 606 variant and never file the excluding
            // form; it only fills periods the preferred tags lack.
            G("RevenueFromContractWithCustomerIncludingAssessedTax"),
            // The dominant pre-ASC 606 total-revenue tag (AAPL, MSFT, … filed it
            // through ~FY2017; deprecated 2018). Last so it only fills periods
            // the modern tags lack — without it those companies' revenue series
            // start mid-history.
            G("SalesRevenueNet"),
            // Pre-2019 real-estate total revenue (deprecated with ASC 842):
            // REITs filed it instead of SalesRevenueNet, so without it their
            // revenue series starts at the ASC 606 transition.
            G("RealEstateRevenueNet"),
            I("Revenue"),
            // Aggregate top line including other operating income, not the
            // contract-fee subset. IAS 1 common-practice taxonomy element.
            I("RevenueAndOperatingIncome"),
            I("RevenueFromContractsWithCustomers"),
        ],
        // Financial-sector top lines: banks, broker-dealers and insurers never
        // file the operating-company revenue tags above.
        ["interest-and-dividend-income"] = [G("InterestAndDividendIncomeOperating")],
        ["net-interest-income"] = [G("InterestIncomeExpenseNet")],
        ["noninterest-income"] = [G("NoninterestIncome")],
        ["total-net-revenue"] = [G("RevenuesNetOfInterestExpense")],
        ["premiums-earned"] = [G("PremiumsEarnedNet"), I("NetEarnedPremium")],
        // REIT top-line detail: lessors report rental revenue under the lease
        // tags, not the contract-with-customer tags. LeaseIncome (operating +
        // sales-type/direct-financing income) is the broadest; the operating
        // component fills filers that never report the total; the pre-ASC 842
        // tag covers history before 2019.
        ["rental-income"] =
        [
            G("LeaseIncome"),
            G("OperatingLeaseLeaseIncome"),
            G("OperatingLeasesIncomeStatementLeaseRevenue"),
        ],
        ["cost-of-revenue"] =
        [
            G("CostOfRevenue"),
            G("CostOfGoodsAndServicesSold"),
            G("CostOfGoodsSold"),
            I("CostOfSales"),
        ],
        ["gross-profit"] = [G("GrossProfit"), I("GrossProfit")],
        ["research-and-development"] =
        [
            G("ResearchAndDevelopmentExpense"),
            // Software companies (ADBE, …) report R&D under the
            // software-development-cost variant instead of the generic tag.
            G("ResearchAndDevelopmentExpenseSoftwareExcludingAcquiredInProcessCost"),
            G("ResearchAndDevelopmentExpenseExcludingAcquiredInProcessCost"),
            I("ResearchAndDevelopmentExpense"),
        ],
        ["selling-general-and-administrative"] =
        [
            G("SellingGeneralAndAdministrativeExpense"),
            I("SellingGeneralAndAdministrativeExpense"),
        ],
        ["selling-and-marketing"] =
        [
            G("SellingAndMarketingExpense"),
            I("DistributionCosts"),
            I("SalesAndMarketingExpense"),
        ],
        ["general-and-administrative"] =
        [
            G("GeneralAndAdministrativeExpense"),
            I("AdministrativeExpense"),
            I("GeneralAndAdministrativeExpense"),
        ],
        // The amortization parts DepreciationTotal sums, as depreciation reads its own. IFRS's
        // AmortisationIntangibleAssetsOtherThanGoodwill is left out: it is a line of the movement table, which also holds
        // amortization capitalized into other assets.
        ["amortization-of-intangibles"] = [.. DepreciationTotal.AmortizationPartRefs],
        // The depreciation a filer states on its own line, for a company that tags no D&A total. The same
        // depreciation parts DepreciationTotal sums, so the two never disagree; one part alone is never the D&A total.
        ["depreciation"] = [.. DepreciationTotal.DepreciationPartRefs],
        ["restructuring"] = [G("RestructuringCharges")],
        // IFRS's OperatingExpense is every operating expense, so it can hold cost of sales and is never this line.
        ["operating-expenses"] =
        [
            G("OperatingExpenses"),
            I("OperatingExpenseExcludingCostOfSales"),
        ],
        // Companies that present no gross-profit subtotal report this combined
        // figure instead; it INCLUDES cost of revenue, so it is a separate
        // line, never a fallback for operating-expenses.
        ["total-costs-and-expenses"] = [G("CostsAndExpenses")],
        // Filers present this both with and without cost of revenue: for some it
        // equals revenue less operating income, for others it sits below a cost
        // of revenue larger than itself. It is therefore its own line and a
        // fallback for neither operating-expenses nor total-costs-and-expenses.
        ["operating-costs-and-expenses"] = [G("OperatingCostsAndExpenses")],
        ["operating-income"] = [G("OperatingIncomeLoss"), I("ProfitLossFromOperatingActivities")],
        // InterestExpense was deprecated from the 2024 taxonomy; banks continue the
        // series under the operating variant (nonfinancial filers moved to the
        // nonoperating one), so without the fallback a bank's interest-expense
        // series ends mid-2024 (JPM stops at 2024-03-31 without it). The interest-on-debt tags stand in only where
        // a filing's income statement presents them as its interest line (AnchoredStandIns.InterestExpense).
        ["interest-expense"] =
        [
            G("InterestExpense"),
            G("InterestExpenseNonoperating"),
            G("InterestExpenseOperating"),
            I("FinanceCosts"),
            // Some IFRS filers present interest expense under this element instead of FinanceCosts;
            // placed after FinanceCosts so filers tagging both keep their existing series.
            I("InterestExpense"),
        ],
        // Banks report the income statement's gross interest-income line under the
        // operating tag while ALSO tagging the narrow investment-interest sub-item
        // (JPM FY2024: $193.9B vs $23.1B). Preferring the narrow tag printed it as
        // the bank's "Interest Income" beside a five-times-larger Net Interest
        // Income — arithmetically impossible on one statement. Nonfinancial filers
        // never tag the operating variant, so their series are unaffected.
        ["interest-income"] = [G("InterestIncomeOperating"), G("InvestmentIncomeInterest")],
        ["other-nonoperating-income"] =
        [
            G("NonoperatingIncomeExpense"),
            G("OtherNonoperatingIncomeExpense"),
        ],
        ["pretax-income"] =
        [
            G(
                "IncomeLossFromContinuingOperationsBeforeIncomeTaxesExtraordinaryItemsNoncontrollingInterest"
            ),
            G(
                "IncomeLossFromContinuingOperationsBeforeIncomeTaxesMinorityInterestAndIncomeLossFromEquityMethodInvestments"
            ),
            I("ProfitLossBeforeTax"),
        ],
        ["income-tax"] = [G("IncomeTaxExpenseBenefit"), I("IncomeTaxExpenseContinuingOperations")],
        // ProfitLoss (net income including noncontrolling interests) last: it
        // only fills filers that never report the parent-attributable figure.
        ["net-income"] =
        [
            G("NetIncomeLoss"),
            I("ProfitLossAttributableToOwnersOfParent"),
            G("ProfitLoss"),
            I("ProfitLoss"),
        ],
        // Keep both US figures ahead of IFRS for mixed filings. Within each taxonomy the
        // figure attributable to owners takes precedence over the inclusive total.
        ["comprehensive-income"] =
        [
            G("ComprehensiveIncomeNetOfTax"),
            G("ComprehensiveIncomeNetOfTaxIncludingPortionAttributableToNoncontrollingInterest"),
            I("ComprehensiveIncomeAttributableToOwnersOfParent"),
            I("ComprehensiveIncome"),
        ],
        // Filers whose basic and diluted EPS are identical (no dilutive securities) may report
        // only the combined element; placed after the split-out elements so filers tagging both
        // keep their existing series.
        ["eps-basic"] =
        [
            G("EarningsPerShareBasic"),
            I("BasicEarningsLossPerShare"),
            G("EarningsPerShareBasicAndDiluted"),
            I("BasicAndDilutedEarningsLossPerShare"),
        ],
        ["eps-diluted"] =
        [
            G("EarningsPerShareDiluted"),
            I("DilutedEarningsLossPerShare"),
            G("EarningsPerShareBasicAndDiluted"),
            I("BasicAndDilutedEarningsLossPerShare"),
        ],
        // A registered fund's headline per-share figure; its shareholder reports tag no EPS.
        ["nav-per-share"] = [G("NetAssetValuePerShare")],
        ["weighted-average-shares-basic"] =
        [
            G("WeightedAverageNumberOfSharesOutstandingBasic"),
            // Filers whose basic and diluted share counts are equal (no dilutive
            // securities) report only the combined tag; it fills the basic series
            // where the split-out basic tag is absent.
            G("WeightedAverageNumberOfShareOutstandingBasicAndDiluted"),
            I("WeightedAverageShares"),
        ],
        ["weighted-average-shares-diluted"] =
        [
            G("WeightedAverageNumberOfDilutedSharesOutstanding"),
            // The same combined tag fills the diluted series for those filers, so
            // the basic-and-diluted vintage never lists as its own picker entry.
            G("WeightedAverageNumberOfShareOutstandingBasicAndDiluted"),
            I("AdjustedWeightedAverageShares"),
        ],

        // ── Balance sheet ───────────────────────────────────────────────────
        ["cash"] =
        [
            G("CashAndCashEquivalentsAtCarryingValue"),
            // Post-ASU 2016-18 filers may only report the restricted-cash-
            // inclusive total; it fills periods the pure tag lacks.
            G("CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalents"),
            I("CashAndCashEquivalents"),
        ],
        ["short-term-investments"] = [G("ShortTermInvestments"), G("MarketableSecuritiesCurrent")],
        // IFRS filers may report the current investment balance as three additive
        // measurement-category siblings. Keep them separate here; consumers must sum an exact
        // same-statement column and must never treat these aliases as alternatives.
        ["current-financial-assets-fvtpl"] =
        [
            I("CurrentFinancialAssetsAtFairValueThroughProfitOrLoss"),
        ],
        ["current-financial-assets-fvoci"] =
        [
            I("CurrentFinancialAssetsAtFairValueThroughOtherComprehensiveIncome"),
        ],
        ["current-financial-assets-amortised-cost"] = [I("CurrentFinancialAssetsAtAmortisedCost")],
        // The tags with no due date or combined with notes, loans or other receivables stand in only where a balance
        // sheet presents them as this line (AnchoredStandIns.AccountsReceivable, CombinedReceivables): beside the tags
        // here they often hold a note's figure.
        ["accounts-receivable"] =
        [
            G("AccountsReceivableNetCurrent"),
            G("ReceivablesNetCurrent"),
            I("CurrentTradeReceivables"),
            I("TradeAndOtherCurrentReceivables"),
        ],
        ["inventory"] = [G("InventoryNet"), I("Inventories")],
        ["current-assets"] = [G("AssetsCurrent"), I("CurrentAssets")],
        // The line combined with finance lease assets stands in, labelled, where a balance sheet presents it
        // (AnchoredStandIns.PropertyPlantAndEquipment).
        ["property-plant-and-equipment"] =
        [
            G("PropertyPlantAndEquipmentNet"),
            I("PropertyPlantAndEquipment"),
        ],
        ["operating-lease-assets"] = [G("OperatingLeaseRightOfUseAsset"), I("RightofuseAssets")],
        ["goodwill"] = [G("Goodwill"), I("Goodwill")],
        // The total first: the finite-lived figure leaves out indefinite-lived brands and licences,
        // so it stands in only for a filer that never states the total.
        ["intangible-assets"] =
        [
            G("IntangibleAssetsNetExcludingGoodwill"),
            I("IntangibleAssetsOtherThanGoodwill"),
            G("FiniteLivedIntangibleAssetsNet"),
        ],
        ["long-term-investments"] = [G("LongTermInvestments"), G("MarketableSecuritiesNoncurrent")],
        ["total-assets"] = [G("Assets"), I("Assets")],
        // TradeAndOtherCurrentPayables adds other payables to the trade ones, so it is never this line.
        ["accounts-payable"] =
        [
            G("AccountsPayableCurrent"),
            G("AccountsPayableTradeCurrent"),
            I("TradeAndOtherCurrentPayablesToTradeSuppliers"),
        ],
        ["accrued-liabilities"] = [G("AccruedLiabilitiesCurrent")],
        ["deferred-revenue"] =
        [
            G("ContractWithCustomerLiabilityCurrent"),
            G("DeferredRevenueCurrent"),
            I("CurrentContractLiabilities"),
        ],
        // On a date the filer reclassifies current debt as long-term, the balance sheet's own line reads first
        // (AnchoredStandIns.ShortTermDebtWithLeases).
        ["short-term-debt"] =
        [
            G("DebtCurrent"),
            G("LongTermDebtCurrent"),
            G("ShortTermBorrowings"),
            // The IFRS total of short-term borrowings and the current portion of long-term ones, ahead of those
            // two lines, which are parts of it.
            I("CurrentBorrowingsAndCurrentPortionOfNoncurrentBorrowings"),
            I("CurrentBorrowings"),
            I("CurrentPortionOfLongtermBorrowings"),
            I("ShorttermBorrowings"),
        ],
        ["current-liabilities"] = [G("LiabilitiesCurrent"), I("CurrentLiabilities")],
        // LongTermDebt (the total including the current portion) last: it only
        // fills filers that never split out the noncurrent portion. The IFRS non-current loans line is one type
        // of borrowing, read under the by-type rule (AnchoredStandIns.LongTermDebt). The line combined with finance
        // lease obligations stands in, labelled, where a balance sheet presents it
        // (AnchoredStandIns.LongTermDebtWithLeases).
        ["long-term-debt"] =
        [
            G("LongTermDebtNoncurrent"),
            G("LongTermDebt"),
            I("LongtermBorrowings"),
        ],
        ["operating-lease-liabilities"] =
        [
            G("OperatingLeaseLiabilityNoncurrent"),
            G("OperatingLeaseLiability"),
        ],
        ["deferred-revenue-noncurrent"] =
        [
            G("ContractWithCustomerLiabilityNoncurrent"),
            G("DeferredRevenueNoncurrent"),
            I("NoncurrentContractLiabilities"),
        ],
        ["total-liabilities"] = [G("Liabilities"), I("Liabilities")],
        // IFRS's IssuedCapital is the nominal value of every class of share, preference shares included, so it is never
        // this line; SharePremium is likewise narrower than additional paid-in capital.
        ["common-stock-value"] =
        [
            G("CommonStockValue"),
            G("CommonStocksIncludingAdditionalPaidInCapital"),
            I("IssuedCapitalOrdinaryShares"),
        ],
        ["additional-paid-in-capital"] =
        [
            G("AdditionalPaidInCapital"),
            I("AdditionalPaidinCapital"),
        ],
        ["retained-earnings"] = [G("RetainedEarningsAccumulatedDeficit"), I("RetainedEarnings")],
        ["accumulated-oci"] =
        [
            G("AccumulatedOtherComprehensiveIncomeLossNetOfTax"),
            I("AccumulatedOtherComprehensiveIncome"),
        ],
        ["treasury-stock"] =
        [
            G("TreasuryStockValue"),
            G("TreasuryStockCommonValue"),
            I("TreasuryShares"),
        ],
        ["stockholders-equity"] =
        [
            G("StockholdersEquity"),
            G("StockholdersEquityIncludingPortionAttributableToNoncontrollingInterest"),
            I("EquityAttributableToOwnersOfParent"),
            I("Equity"),
        ],
        ["total-liabilities-and-equity"] =
        [
            G("LiabilitiesAndStockholdersEquity"),
            I("EquityAndLiabilities"),
        ],
        // The issuer's common shares outstanding at a point in time. The dei cover-page
        // count (as of the filing date) leads; the us-gaap balance-sheet count fills the
        // periods the cover-page tag lacks. Both name the same measure — one line, not two
        // near-duplicate picker entries. Single-class filers report the cover-page tag
        // consolidated (no dimension); multi-class filers report it only per share class,
        // so a consolidated fact is absent and the entity total is the sum across classes.
        ["shares-outstanding"] =
        [
            new(FactTaxonomy.Dei, "EntityCommonStockSharesOutstanding"),
            G("CommonStockSharesOutstanding"),
        ],

        // ── Cash flow ───────────────────────────────────────────────────────
        ["depreciation-and-amortization"] =
        [
            G("DepreciationDepletionAndAmortization"),
            G("DepreciationAmortizationAndAccretionNet"),
            // Capital-heavy filers (REITs) tag the cash-flow add-back with the
            // plain income-statement element instead of the DD&A variants.
            G("DepreciationAndAmortization"),
            I("DepreciationAndAmortisationExpense"),
            // The cash-flow add-back of the same total, for IFRS filers that tag it only there. The depreciation-only
            // and amortisation-only lines are parts of it, never members: DepreciationTotal sums them.
            I("AdjustmentsForDepreciationAndAmortisationExpense"),
        ],
        ["share-based-compensation"] =
        [
            G("ShareBasedCompensation"),
            I(
                "ExpenseFromSharebasedPaymentTransactionsInWhichGoodsOrServicesReceivedDidNotQualifyForRecognitionAsAssets"
            ),
            I("AdjustmentsForSharebasedPayments"),
        ],
        ["deferred-income-taxes"] =
        [
            G("DeferredIncomeTaxExpenseBenefit"),
            G("DeferredIncomeTaxesAndTaxCredits"),
            // DeferredTaxExpenseIncome is left out: it is not limited to profit or loss, and filers state both beside
            // each other at different amounts.
            I("DeferredTaxExpenseIncomeRecognisedInProfitOrLoss"),
            I("AdjustmentsForDeferredTaxExpense"),
        ],
        ["operating-cash-flow"] =
        [
            G("NetCashProvidedByUsedInOperatingActivities"),
            G("NetCashProvidedByUsedInOperatingActivitiesContinuingOperations"),
            I("CashFlowsFromUsedInOperatingActivities"),
        ],
        ["capital-expenditures"] =
        [
            G("PaymentsToAcquirePropertyPlantAndEquipment"),
            G("PaymentsToAcquireProductiveAssets"),
            I("PurchaseOfPropertyPlantAndEquipmentClassifiedAsInvestingActivities"),
            // IFRS's one line for property, intangible and other noncurrent asset purchases, the counterpart of
            // PaymentsToAcquireProductiveAssets, only where the filer states no property-only line.
            I(
                "PurchaseOfPropertyPlantAndEquipmentIntangibleAssetsOtherThanGoodwillInvestmentPropertyAndOtherNoncurrentAssets"
            ),
        ],
        // IAS 7 states this cash flow net of the cash acquired, as the US GAAP element does.
        ["acquisitions"] =
        [
            G("PaymentsToAcquireBusinessesNetOfCashAcquired"),
            I(
                "CashFlowsUsedInObtainingControlOfSubsidiariesOrOtherBusinessesClassifiedAsInvestingActivities"
            ),
        ],
        ["investing-cash-flow"] =
        [
            G("NetCashProvidedByUsedInInvestingActivities"),
            G("NetCashProvidedByUsedInInvestingActivitiesContinuingOperations"),
            I("CashFlowsFromUsedInInvestingActivities"),
        ],
        ["share-repurchases"] =
        [
            G("PaymentsForRepurchaseOfCommonStock"),
            I("PaymentsToAcquireOrRedeemEntitysShares"),
        ],
        ["dividends-paid"] =
        [
            G("PaymentsOfDividends"),
            G("PaymentsOfDividendsCommonStock"),
            // IFRS's DividendsPaid is left out: it is the statement of changes in equity's dividends, declared rather
            // than paid and to every owner. The total leads because a filer can tag a mere part of its dividends as
            // the parent's (Equinor, 2025: 269M of 4,791M); where a filing's own parts add up to its total, the
            // parent's line reads the period instead (AnchoredStandIns.ParentsDividends).
            I("DividendsPaidClassifiedAsFinancingActivities"),
            I("DividendsPaidToEquityHoldersOfParentClassifiedAsFinancingActivities"),
        ],
        ["debt-issued"] =
        [
            G("ProceedsFromIssuanceOfLongTermDebt"),
            I("ProceedsFromCurrentBorrowings"),
            I("ProceedsFromNoncurrentBorrowings"),
        ],
        ["debt-repaid"] =
        [
            G("RepaymentsOfLongTermDebt"),
            G("RepaymentsOfDebt"),
            I("RepaymentsOfNoncurrentBorrowings"),
            I("RepaymentsOfBondsNotesAndDebentures"),
        ],
        ["stock-issued"] = [G("ProceedsFromIssuanceOfCommonStock"), I("ProceedsFromIssuingShares")],
        ["financing-cash-flow"] =
        [
            G("NetCashProvidedByUsedInFinancingActivities"),
            G("NetCashProvidedByUsedInFinancingActivitiesContinuingOperations"),
            I("CashFlowsFromUsedInFinancingActivities"),
        ],
        ["fx-effect-on-cash"] =
        [
            G(
                "EffectOfExchangeRateOnCashCashEquivalentsRestrictedCashAndRestrictedCashEquivalents"
            ),
            G("EffectOfExchangeRateOnCashAndCashEquivalents"),
            I("EffectOfExchangeRateChangesOnCashAndCashEquivalents"),
        ],
        ["net-change-in-cash"] =
        [
            // The modern (post-ASU 2016-18) tag first; the pre-2018 tag fills
            // older periods, the exchange-rate-excluding variant fills filers
            // that only report that shape.
            G(
                "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalentsPeriodIncreaseDecreaseIncludingExchangeRateEffect"
            ),
            G("CashAndCashEquivalentsPeriodIncreaseDecrease"),
            G(
                "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalentsPeriodIncreaseDecreaseExcludingExchangeRateEffect"
            ),
            I("IncreaseDecreaseInCashAndCashEquivalents"),
        ],

        // ── Note disclosures (on no statement) ──────────────────────────────
        // Contracted revenue not yet recognised. The consolidated total only: the amounts
        // by expected timing carry a dimension, so they never reach a consolidated series.
        ["remaining-performance-obligation"] =
        [
            G("RevenueRemainingPerformanceObligation"),
            I("TransactionPriceAllocatedToRemainingPerformanceObligations"),
        ],
        // Cost of unvested awards not yet expensed. The total tag only: a filer that tags it
        // per award type states no total, and one award type alone would understate it.
        ["unrecognized-share-based-compensation"] =
        [
            G(
                "EmployeeServiceShareBasedCompensationNonvestedAwardsTotalCompensationCostNotYetRecognized"
            ),
        ],
    };

    // Spelt-out synonyms normalise onto a canonical key so callers can use
    // natural phrasing ("net income", "r&d", "diluted eps").
    private static readonly Dictionary<string, string> Synonyms = new()
    {
        ["sales"] = "revenue",
        ["net-revenue"] = "revenue",
        ["total-revenue"] = "revenue",
        ["cogs"] = "cost-of-revenue",
        ["rnd"] = "research-and-development",
        ["r-and-d"] = "research-and-development",
        ["r&d"] = "research-and-development",
        ["sga"] = "selling-general-and-administrative",
        ["sg&a"] = "selling-general-and-administrative",
        ["operating-profit"] = "operating-income",
        ["net-profit"] = "net-income",
        ["earnings"] = "net-income",
        ["diluted-eps"] = "eps-diluted",
        ["basic-eps"] = "eps-basic",
        ["cash-and-equivalents"] = "cash",
        ["cash-and-cash-equivalents"] = "cash",
        ["cash-equivalents"] = "cash",
        ["assets"] = "total-assets",
        ["liabilities"] = "total-liabilities",
        ["equity"] = "stockholders-equity",
        ["ocf"] = "operating-cash-flow",
        ["capex"] = "capital-expenditures",
        ["buybacks"] = "share-repurchases",
        ["stock-buybacks"] = "share-repurchases",
        ["dividends"] = "dividends-paid",
        ["d-and-a"] = "depreciation-and-amortization",
        ["d&a"] = "depreciation-and-amortization",
        ["sbc"] = "share-based-compensation",
        ["stock-based-compensation"] = "share-based-compensation",
        ["ppe"] = "property-plant-and-equipment",
        ["pp&e"] = "property-plant-and-equipment",
        ["aoci"] = "accumulated-oci",
        ["apic"] = "additional-paid-in-capital",
        ["nav"] = "nav-per-share",
        ["net-asset-value-per-share"] = "nav-per-share",
        ["rpo"] = "remaining-performance-obligation",
        ["remaining-performance-obligations"] = "remaining-performance-obligation",
        ["unrecognized-stock-based-compensation"] = "unrecognized-share-based-compensation",
        ["unrecognized-sbc"] = "unrecognized-share-based-compensation",
    };

    // Enterprise value subtracts the ordinary alias alongside cash. A reported current investment
    // can answer a direct question without qualifying for that calculation.
    private static readonly IReadOnlyList<ConceptRef> ReportedShortTermInvestments =
    [
        .. Map["short-term-investments"],
        I("CurrentInvestments"),
    ];

    // Balance-sheet positions and share counts: each value is as of a date, so a series of
    // them is identified by that date, never by the fiscal period the filing stamped on it.
    private static readonly HashSet<string> InstantAliases =
    [
        "cash",
        "short-term-investments",
        "current-financial-assets-fvtpl",
        "current-financial-assets-fvoci",
        "current-financial-assets-amortised-cost",
        "accounts-receivable",
        "inventory",
        "current-assets",
        "property-plant-and-equipment",
        "operating-lease-assets",
        "goodwill",
        "intangible-assets",
        "long-term-investments",
        "total-assets",
        "accounts-payable",
        "accrued-liabilities",
        "deferred-revenue",
        "short-term-debt",
        "current-liabilities",
        "long-term-debt",
        "operating-lease-liabilities",
        "deferred-revenue-noncurrent",
        "total-liabilities",
        "common-stock-value",
        "additional-paid-in-capital",
        "retained-earnings",
        "accumulated-oci",
        "treasury-stock",
        "stockholders-equity",
        "total-liabilities-and-equity",
        "shares-outstanding",
        "nav-per-share",
        "remaining-performance-obligation",
        "unrecognized-share-based-compensation",
    ];

    // Flows whose discrete quarters add up to the fiscal year, so a quarter a filer reports only
    // inside a cumulative figure can be worked out from that year's own figures. Per-share values,
    // share counts, balances and lines that mix several measures never add up that way.
    private static readonly HashSet<string> AdditiveFlowAliases =
    [
        "revenue",
        "net-interest-income",
        "noninterest-income",
        "cost-of-revenue",
        "gross-profit",
        "operating-income",
        "net-income",
        "research-and-development",
        "selling-general-and-administrative",
        "interest-expense",
        "pretax-income",
        "income-tax",
        "depreciation-and-amortization",
        "depreciation",
        "share-based-compensation",
        "deferred-income-taxes",
        "operating-cash-flow",
        "capital-expenditures",
        "acquisitions",
        "investing-cash-flow",
        "share-repurchases",
        "dividends-paid",
        "debt-issued",
        "debt-repaid",
        "stock-issued",
        "financing-cash-flow",
        "fx-effect-on-cash",
        "net-change-in-cash",
    ];

    public static IReadOnlyCollection<string> SupportedAliases => Map.Keys;

    /// <summary>The alias's canonical name, its synonyms resolved; null for an unknown alias.</summary>
    public static string Canonical(string alias)
    {
        var key = Normalize(alias);
        key = Synonyms.GetValueOrDefault(key, key);
        return Map.ContainsKey(key) ? key : null;
    }

    /// <summary>Whether the alias's discrete quarters add up to its fiscal year.</summary>
    public static bool IsAdditiveFlow(string alias) =>
        Canonical(alias) is { } key && AdditiveFlowAliases.Contains(key);

    /// <summary>Whether the alias names a value as of a date rather than a flow over a period.</summary>
    public static bool IsInstant(string alias)
    {
        var key = Normalize(alias);
        return InstantAliases.Contains(Synonyms.GetValueOrDefault(key, key));
    }

    /// <summary>
    /// Whether <paramref name="concepts"/> is the list <see cref="TryResolveReported"/> gives for an alias <see cref="IsInstant"/> accepts.
    /// </summary>
    public static bool AreInstant(IReadOnlyList<ConceptRef> concepts) =>
        InstantAliases.Any(alias =>
            TryResolveReported(alias, out var instant) && ReferenceEquals(instant, concepts)
        );

    public static bool TryResolve(string alias, out IReadOnlyList<ConceptRef> concepts)
    {
        var key = Normalize(alias);
        if (Synonyms.TryGetValue(key, out var canonical))
            key = canonical;
        if (Map.TryGetValue(key, out var refs))
        {
            concepts = refs;
            return true;
        }

        concepts = [];
        return false;
    }

    /// <summary>
    /// Direct fact histories and comparisons only. Statements, charts and valuation inputs
    /// use <see cref="TryResolve"/> so a reported investment never changes their totals.
    /// </summary>
    public static bool TryResolveReported(string alias, out IReadOnlyList<ConceptRef> concepts)
    {
        if (!TryResolve(alias, out concepts))
            return false;
        if (ReferenceEquals(concepts, Map["short-term-investments"]))
            concepts = ReportedShortTermInvestments;
        return true;
    }

    private static string Normalize(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
            return string.Empty;
        return alias
            .Trim()
            .ToLowerInvariant()
            .Replace(" & ", "&")
            .Replace(' ', '-')
            .Replace('_', '-')
            .Replace("/", "-");
    }
}
