using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The depreciation and amortization the calculation arcs of ESEF reports prove, from their recorded FY2025 blocks, in
/// millions unless noted. Schneider's cash-flow block ties with 871 and 781 under the plain add-back and a 53 impairment
/// add-back beside them against 457 stated (1,705 including impairment; FY2024 822, 716 and 31, 1,569). Legrand's four
/// lines under the add-back that includes impairment (409.1), Safran's report states the charge itself, Wolters Kluwer's
/// the line that includes impairment. EMGS's income statement block holds 2.355, 2.388 and 1.782 (thousands of dollars
/// 6,525), Teleperformance's 268, 218, 234 and 19 (739), Kesko's 359.1 and a line that includes impairment (598.2),
/// and abrdn's holds only the amortisation and impairment of acquired intangibles. A UK filer's cash-flow block holds
/// company depreciation beside an IFRS amortisation add-back (42.7). A report under the <see cref="Constructed"/>
/// accession is made up for its test.
/// </summary>
public class CalculatedDepreciationPartsTests
{
    private const string Constructed = "0000000000-00-000000";
    private const decimal Million = 1_000_000m;
    private const string Plain = ReportedDepreciationParts.PlainTag;
    private const string WithImpairment = ReportedDepreciationParts.WithImpairmentTag;
    private const string Impairment =
        "AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss";

    private static CalculationReport Report(
        string document,
        string accession,
        string filed,
        string unit = "EUR",
        decimal scale = Million
    ) => new(new Guid(document), accession, filed, unit, scale);

    private static CalculationReport Schneider() =>
        Report(
                "af6fa700-bcc2-4248-94f8-4b481a1e26b3",
                "969500A1YF1XUYYXS284-20251231-FR",
                "2026-04-07"
            )
            .Block(
                "Resultat",
                "ifrs:ProfitLossFromOperatingActivities",
                ("schneiderelectric:Ebita", 1m),
                ("ifrs:ImpairmentLossRecognisedInProfitOrLossIntangibleAssetsAndGoodwill", -1m)
            )
            .Block(
                "EtatDesFluxDeTresorerie",
                "ifrs:CashFlowsFromUsedInOperationsBeforeChangesInWorkingCapital",
                ("ifrs:OtherAdjustmentsForNoncashItems", 1m),
                ("ifrs:AdjustmentsForIncomeTaxExpense", 1m),
                ("ifrs:AdjustmentsForLossesGainsOnDisposalOfNoncurrentAssets", 1m),
                ("ifrs:AdjustmentsForProvisions", 1m),
                (
                    "ifrs:AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss",
                    1m
                ),
                (
                    "schneiderelectric:AdjustmentsForDepreciationOfIntangibleAssetsOtherThanGoodwill",
                    1m
                ),
                ("schneiderelectric:AdjustmentsForDepreciationOfPropertyPlantAndEquipment", 1m),
                ("ifrs:ProfitLoss", 1m),
                (
                    "ifrs:AdjustmentsForUndistributedProfitsOfInvestmentsAccountedForUsingEquityMethod",
                    -1m
                ),
                ("ifrs:IncomeTaxesPaidRefundClassifiedAsOperatingActivities", -1m),
                (
                    "schneiderelectric:AdjustmentsForImpairmentOfInvestmentsInAssociatesAndJointVentures",
                    -1m
                )
            )
            .Company(
                "schneiderelectric:AdjustmentsForDepreciationOfIntangibleAssetsOtherThanGoodwill",
                "Adjustments for depreciation of intangible assets other than goodwill",
                under: [Plain]
            )
            .Company(
                "schneiderelectric:AdjustmentsForDepreciationOfPropertyPlantAndEquipment",
                "Adjustments for depreciation of property, plant and equipment",
                under: [Plain]
            )
            .Company(
                "schneiderelectric:AdjustmentsForImpairmentOfInvestmentsInAssociatesAndJointVentures",
                "Adjustments for impairment of investments in associates and joint ventures",
                under: [Impairment]
            )
            .Company(
                "schneiderelectric:DepreciationOfInvestmentsInAssociatesAndJointVentures",
                "Depreciation of investments in associates and joint ventures",
                under:
                [
                    "ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod",
                ]
            )
            .Company("schneiderelectric:Ebita", "EBITA")
            .V(
                "ifrs:AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss",
                53,
                31
            )
            .V("ifrs:AdjustmentsForIncomeTaxExpense", 1455, 1398)
            .V("ifrs:AdjustmentsForLossesGainsOnDisposalOfNoncurrentAssets", -25, -115)
            .V("ifrs:AdjustmentsForProvisions", 106, 93)
            .V(
                "ifrs:AdjustmentsForUndistributedProfitsOfInvestmentsAccountedForUsingEquityMethod",
                14,
                17
            )
            .V("ifrs:CashFlowsFromUsedInOperationsBeforeChangesInWorkingCapital", 6748, 6308)
            .V("ifrs:ImpairmentLossRecognisedInProfitOrLossIntangibleAssetsAndGoodwill", 457, 406)
            .V("ifrs:IncomeTaxExpenseContinuingOperations", 1455, 1398)
            .V("ifrs:IncomeTaxesPaidRefundClassifiedAsOperatingActivities", 1418, 1479)
            .V("ifrs:OtherAdjustmentsForNoncashItems", 200, 200)
            .V("ifrs:ProfitLoss", 4351, 4439)
            .V("ifrs:ProfitLossBeforeTax", 6180, 6040)
            .V("ifrs:ProfitLossFromOperatingActivities", 6699, 6449)
            .V(
                "schneiderelectric:AdjustmentsForDepreciationOfIntangibleAssetsOtherThanGoodwill",
                781,
                716
            )
            .V("schneiderelectric:AdjustmentsForDepreciationOfPropertyPlantAndEquipment", 871, 822)
            .V(
                "schneiderelectric:AdjustmentsForImpairmentOfInvestmentsInAssociatesAndJointVentures",
                -388,
                -220
            )
            .V("schneiderelectric:Ebita", 7156, 6855);

    private static CalculationReport Legrand() =>
        Report(
                "523b21a7-47d6-463a-8e93-afccdf5b8bda",
                "969500XXRPGD7HCAFA90-20251231-FR",
                "2026-04-09"
            )
            .Block(
                "ias_7_role-510000_extended",
                "ifrs:CashFlowsFromUsedInOperatingActivities",
                ("ifrs:ProfitLoss", 1m),
                ("ifrs:AdjustmentsForDecreaseIncreaseInInventories", 1m),
                ("ifrs:AdjustmentsForDecreaseIncreaseInTradeAccountReceivable", 1m),
                ("ifrs:AdjustmentsForIncreaseDecreaseInTradeAccountPayable", 1m),
                ("ifrs:AdjustmentsForUnrealisedForeignExchangeLossesGains", 1m),
                ("ifrs:OtherAdjustmentsForNoncashItems", 1m),
                ("ifrs:AdjustmentsForLossesGainsOnDisposalOfNoncurrentAssets", 1m),
                ("ifrs:AdjustmentsForImpairmentLossRecognisedInProfitOrLossGoodwill", 1m),
                (
                    "ifrs:AdjustmentsForUndistributedProfitsOfInvestmentsAccountedForUsingEquityMethod",
                    1m
                ),
                ("ifrs:AdjustmentsForInterestExpense", 1m),
                ("legrand:AdjustmentsForIncreaseDecreaseInotherNonCurrentAssetsAndLiabilities", 1m),
                ("legrand:AdjustmentsForIncreaseDecreaseInOtherOperatingAssetsAndLiabilities", 1m),
                (
                    "legrand:AdjustmentsForDepreciationAndAmortisationOfCapitalizedDevelopmentCosts",
                    1m
                ),
                ("legrand:AdjustmentsForDepreciationAndAmortisationOfRightOfUseAssets", 1m),
                ("legrand:AdjustmentsForDepreciationAndAmortisationOfTangibleAssets", 1m),
                ("legrand:AdjustmentsForDepreciationAndAmortisationOfIntangibleAssets", 1m),
                ("legrand:AdjustmentsForDeferredTaxesReversingInTheLongTerm", 1m)
            )
            .Company(
                "legrand:AdjustmentsForDeferredTaxesReversingInTheLongTerm",
                "Adjustments for deferred taxes reversing in the long term",
                under: ["AdjustmentsForIncomeTaxExpense"]
            )
            .Company(
                "legrand:AdjustmentsForDepreciationAndAmortisationOfCapitalizedDevelopmentCosts",
                "Adjustments for depreciation and amortisation of capitalized development costs",
                under: [WithImpairment]
            )
            .Company(
                "legrand:AdjustmentsForDepreciationAndAmortisationOfIntangibleAssets",
                "Adjustments for depreciation and amortisation of intangible assets",
                under: [WithImpairment]
            )
            .Company(
                "legrand:AdjustmentsForDepreciationAndAmortisationOfRightOfUseAssets",
                "Adjustments for depreciation and amortisation of right-of-use assets",
                under: [WithImpairment]
            )
            .Company(
                "legrand:AdjustmentsForDepreciationAndAmortisationOfTangibleAssets",
                "Adjustments for depreciation and amortisation of tangible assets",
                under: [WithImpairment]
            )
            .Company(
                "legrand:AdjustmentsForIncreaseDecreaseInOtherOperatingAssetsAndLiabilities",
                "Adjustments for increase (decrease) in other operating assets and liabilities",
                under: ["AdjustmentsForReconcileProfitLoss"],
                over:
                [
                    "AdjustmentsForDecreaseIncreaseInOtherOperatingReceivables",
                    "AdjustmentsForIncreaseDecreaseInOtherOperatingPayables",
                ]
            )
            .Company(
                "legrand:AdjustmentsForIncreaseDecreaseInotherNonCurrentAssetsAndLiabilities",
                "Adjustments for increase decrease inother non current assets and liabilities",
                under: ["AdjustmentsForReconcileProfitLoss"],
                over:
                [
                    "AdjustmentsForDecreaseIncreaseInOtherAssets",
                    "AdjustmentsForIncreaseDecreaseInOtherLiabilities",
                ]
            )
            .V("ifrs:AdjustmentsForDecreaseIncreaseInInventories", -137.4m, -56.5m)
            .V("ifrs:AdjustmentsForDecreaseIncreaseInTradeAccountReceivable", -120.4m, 11.4m)
            .V("ifrs:AdjustmentsForImpairmentLossRecognisedInProfitOrLossGoodwill", 0, 0)
            .V("ifrs:AdjustmentsForIncreaseDecreaseInTradeAccountPayable", 63.8m, -11.7m)
            .V("ifrs:AdjustmentsForInterestExpense", 6.1m, 5.2m)
            .V("ifrs:AdjustmentsForLossesGainsOnDisposalOfNoncurrentAssets", 4.4m, 1.4m)
            .V(
                "ifrs:AdjustmentsForUndistributedProfitsOfInvestmentsAccountedForUsingEquityMethod",
                0,
                0
            )
            .V("ifrs:AdjustmentsForUnrealisedForeignExchangeLossesGains", 1m, 0.1m)
            .V("ifrs:CashFlowsFromUsedInOperatingActivities", 1576.8m, 1523.3m)
            .V("ifrs:OtherAdjustmentsForNoncashItems", 11.3m, 7.8m)
            .V("ifrs:ProfitLoss", 1252.3m, 1168.9m)
            .V("legrand:AdjustmentsForDeferredTaxesReversingInTheLongTerm", -9.5m, 6.7m)
            .V(
                "legrand:AdjustmentsForDepreciationAndAmortisationOfCapitalizedDevelopmentCosts",
                23.7m,
                24.4m
            )
            .V("legrand:AdjustmentsForDepreciationAndAmortisationOfIntangibleAssets", 145.3m, 131m)
            .V("legrand:AdjustmentsForDepreciationAndAmortisationOfRightOfUseAssets", 93.5m, 83.9m)
            .V("legrand:AdjustmentsForDepreciationAndAmortisationOfTangibleAssets", 146.6m, 140.4m)
            .V(
                "legrand:AdjustmentsForIncreaseDecreaseInOtherOperatingAssetsAndLiabilities",
                55.2m,
                -18.5m
            )
            .V(
                "legrand:AdjustmentsForIncreaseDecreaseInotherNonCurrentAssetsAndLiabilities",
                40.9m,
                28.8m
            );

    private static CalculationReport Safran() =>
        Report(
                "b94c043a-51bc-4098-8fac-1b4377ee0ada",
                "969500UIC89GT3UL7L24-20251231-FR",
                "2026-04-07"
            )
            .Block(
                "ias_1_role-320000_extended",
                "safran:ProfitLossFromOrdinaryActivitiesAfterShareOfProfitLossOfAssociatesAndJointVenturesInOperatingActivity",
                (
                    "ifrs:ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod",
                    1m
                ),
                ("safran:OtherIncomesExpensesOperatingRecurring", 1m),
                ("safran:AmortisationsAndProvisionsNetUse", -1m),
                ("ifrs:TaxExpenseOtherThanIncomeTaxExpense", -1m),
                ("ifrs:EmployeeBenefitsExpense", -1m),
                ("ifrs:RawMaterialsAndConsumablesUsed", -1m),
                ("ifrs:OtherWorkPerformedByEntityAndCapitalised", 1m),
                ("ifrs:ChangesInInventoriesOfFinishedGoodsAndWorkInProgress", -1m),
                ("ifrs:Revenue", 1m),
                ("ifrs:ImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss", -1m)
            )
            .Block(
                "ias_7_role-520000_extended",
                "ifrs:CashFlowsFromUsedInOperationsBeforeChangesInWorkingCapital",
                ("ifrs:ProfitLossAttributableToOwnersOfParent", 1m),
                ("safran:AdjustmentsForProvisionsDepreciationAndAmortisationExpense", 1m),
                (
                    "ifrs:AdjustmentsForUndistributedProfitsOfInvestmentsAccountedForUsingEquityMethod",
                    -1m
                ),
                ("ifrs:AdjustmentsForGainsLossesOnChangeInFairValueOfDerivatives", -1m),
                ("ifrs:GainsLossesOnDisposalsOfNoncurrentAssets", -1m),
                ("ifrs:ProfitLossAttributableToNoncontrollingInterests", 1m),
                ("safran:OtherAdjustments", 1m)
            )
            .Company(
                "safran:AdjustmentsForProvisionsDepreciationAndAmortisationExpense",
                "Adjustments for provisions, depreciation and amortisation expense",
                under: ["AdjustmentsToReconcileProfitLossOtherThanChangesInWorkingCapital"],
                over: [WithImpairment, "AdjustmentsForProvisions"]
            )
            .Company(
                "safran:AmortisationsAndProvisionsNetUse",
                "Amortisations and provisions net use",
                under: ["ProfitLossFromOperatingActivities"],
                over: ["DepreciationAndAmortisationExpense"]
            )
            .V("ifrs:AdjustmentsForGainsLossesOnChangeInFairValueOfDerivatives", 5598, -4684)
            .V(
                "ifrs:AdjustmentsForUndistributedProfitsOfInvestmentsAccountedForUsingEquityMethod",
                180,
                120
            )
            .V("ifrs:CashFlowsFromUsedInOperationsBeforeChangesInWorkingCapital", 4650, 4726)
            .V("ifrs:GainsLossesOnDisposalsOfNoncurrentAssets", -50, 47)
            .V("ifrs:ProfitLossAttributableToNoncontrollingInterests", 109, 92)
            .V("ifrs:ProfitLossAttributableToOwnersOfParent", 7177, -667)
            .V("safran:AdjustmentsForProvisionsDepreciationAndAmortisationExpense", 1818, 1691)
            .V("safran:OtherAdjustments", 1274, -907)
            // The charge itself, stated outside the blocks for FY2025 only.
            .V("ifrs:DepreciationAndAmortisationExpense", 1478, null);

    private static CalculationReport WoltersKluwer() =>
        Report(
                "ce83b157-7815-428f-a10d-1d4af139fae7",
                "724500TEM53I0U077B74-20251231-NL",
                "2026-03-18"
            )
            .Block(
                "StatementOfCashFlows",
                "ifrs:AdjustmentsToReconcileProfitLossOtherThanChangesInWorkingCapital",
                ("ifrs:AdjustmentsForIncomeTaxExpense", 1m),
                ("ifrs:AdjustmentsForUndistributedProfitsOfAssociates", -1m),
                ("ifrs:AdjustmentsForFinanceCosts", 1m),
                ("ifrs:" + WithImpairment, 1m),
                ("ifrs:AdjustmentsForSharebasedPayments", 1m)
            )
            .V("ifrs:" + WithImpairment, 477, 479)
            .V("ifrs:AdjustmentsForFinanceCosts", 88, 65)
            .V("ifrs:AdjustmentsForIncomeTaxExpense", 341, 299)
            .V("ifrs:AdjustmentsForSharebasedPayments", 26, 31)
            .V("ifrs:AdjustmentsForUndistributedProfitsOfAssociates", 2, 2)
            .V("ifrs:AdjustmentsToReconcileProfitLossOtherThanChangesInWorkingCapital", 693, 853);

    // The report states thousands of dollars.
    private static CalculationReport Emgs() =>
        Report(
                "44dcebd9-9e64-4bcb-b0cb-1519042a1bec",
                "549300S2KYBXBBBF1I93-20251231-NO",
                "2026-04-29",
                unit: "USD",
                scale: 1000m
            )
            .Block(
                "ConsolidatedIncomeStatement",
                "ifrs:OperatingExpense",
                ("emgs:CharterHireFuelAndCrewExpenses", 1m),
                ("emgs:ReversalOfProvisionToCharterHireFuelAndCrewExpenses", -1m),
                ("ifrs:EmployeeBenefitsExpense", 1m),
                ("ifrs:DepreciationRightofuseAssets", 1m),
                ("emgs:MulticlientAmortisationExpenses", 1m),
                ("emgs:OtherDepreciationAndAmortisation", 1m),
                ("ifrs:ImpairmentLossRecognisedInProfitOrLossPropertyPlantAndEquipment", 1m),
                ("ifrs:MiscellaneousOtherOperatingExpense", 1m)
            )
            .Block(
                "ConsolidatedStatementOfCashFlows",
                "ifrs:CashFlowsFromUsedInOperatingActivities",
                ("ifrs:ProfitLossBeforeTax", 1m),
                ("ifrs:IncomeTaxesPaidClassifiedAsOperatingActivities", -1m),
                ("emgs:AdjustmentsForDepreciationRightOfUseAssets", 1m),
                ("emgs:AdjustmentsForMultiClientAmortisation", 1m),
                ("emgs:AdjustmentsForOtherDepreciationAndAmortisation", 1m),
                (
                    "ifrs:AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss",
                    1m
                ),
                ("ifrs:AdjustmentsForSharebasedPayments", 1m),
                ("ifrs:AdjustmentsForDecreaseIncreaseInTradeAccountReceivable", 1m),
                ("ifrs:AdjustmentsForDecreaseIncreaseInInventories", 1m),
                ("ifrs:AdjustmentsForIncreaseDecreaseInTradeAccountPayable", 1m),
                ("ifrs:OtherAdjustmentsToReconcileProfitLoss", 1m),
                ("ifrs:AdjustmentsForFinanceIncome", -1m),
                ("ifrs:AdjustmentsForFinanceCosts", 1m)
            )
            .Company(
                "emgs:AdjustmentsForDepreciationRightOfUseAssets",
                "Adjustments For Depreciation Right Of Use Assets",
                under: ["AdjustmentsForDepreciationExpense"]
            )
            .Company(
                "emgs:AdjustmentsForMultiClientAmortisation",
                "Adjustments For Multi Client Amortisation",
                under: ["AdjustmentsForAmortisationExpense"]
            )
            .Company(
                "emgs:AdjustmentsForOtherDepreciationAndAmortisation",
                "Adjustments For Other Depreciation And Amortisation",
                under: [Plain]
            )
            .Company(
                "emgs:CharterHireFuelAndCrewExpenses",
                "Charter Hire Fuel And Crew Expenses",
                under: ["OperatingExpense"],
                over: ["FuelExpense"]
            )
            .Company(
                "emgs:MulticlientAmortisationExpenses",
                "Multiclient Amortisation Expenses",
                under: ["AmortisationExpense"]
            )
            .Company(
                "emgs:OtherDepreciationAndAmortisation",
                "Other Depreciation And Amortisation",
                under: ["DepreciationAndAmortisationExpense"]
            )
            .Company(
                "emgs:ReversalOfProvisionToCharterHireFuelAndCrewExpenses",
                "Reversal Of Provision To Charter Hire Fuel and Crew expenses",
                under: ["OperatingExpense"]
            )
            .V("emgs:AdjustmentsForDepreciationRightOfUseAssets", 2363, 2051)
            .V("emgs:AdjustmentsForMultiClientAmortisation", 3206, 1878)
            .V("emgs:AdjustmentsForOtherDepreciationAndAmortisation", 1782, 3130)
            .V("emgs:CharterHireFuelAndCrewExpenses", 16110, 8867)
            .V("emgs:MulticlientAmortisationExpenses", 2388, 1878)
            .V("emgs:OtherDepreciationAndAmortisation", 1782, 3130)
            .V("emgs:ReversalOfProvisionToCharterHireFuelAndCrewExpenses", 0, 2883)
            .V("ifrs:AdjustmentsForDecreaseIncreaseInInventories", 3070, 590)
            .V("ifrs:AdjustmentsForDecreaseIncreaseInTradeAccountReceivable", -979, 223)
            .V("ifrs:AdjustmentsForFinanceCosts", 2497, 2584)
            .V("ifrs:AdjustmentsForFinanceIncome", 0, 0)
            .V(
                "ifrs:AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss",
                3274,
                0
            )
            .V("ifrs:AdjustmentsForIncreaseDecreaseInTradeAccountPayable", -2277, 1574)
            .V("ifrs:AdjustmentsForSharebasedPayments", 0, 0)
            .V("ifrs:CashFlowsFromUsedInOperatingActivities", 1162, 9148)
            .V("ifrs:DepreciationRightofuseAssets", 2355, 1529)
            .V("ifrs:EmployeeBenefitsExpense", 3592, 3536)
            .V("ifrs:ImpairmentLossRecognisedInProfitOrLossPropertyPlantAndEquipment", 4092, 0)
            .V("ifrs:IncomeTaxesPaidClassifiedAsOperatingActivities", 161, 0)
            .V("ifrs:MiscellaneousOtherOperatingExpense", 3874, 3047)
            .V("ifrs:OperatingExpense", 34193, 19104)
            .V("ifrs:OtherAdjustmentsToReconcileProfitLoss", 1370, -6205)
            .V("ifrs:ProfitLossBeforeTax", -12984, 3323);

    private static CalculationReport Teleperformance() =>
        Report(
                "862ea944-23bf-4777-ac42-6d99bbf1ed20",
                "549300FUXSAMQD81FO24-20251231-FR",
                "2026-03-19"
            )
            .Block(
                "IncomeStatement",
                "tep:ProfitLossFromOperatingActivitiesAfterShareOfProfitLossOfAssociatesAndJointVenturesInOperatingActivity",
                (
                    "ifrs:ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod",
                    1m
                ),
                ("ifrs:Revenue", 1m),
                ("ifrs:RevenueFromGovernmentGrants", 1m),
                ("tep:EmployeeExpensenseExcludingSharebasedPaymentTransactions", -1m),
                ("ifrs:ServicesExpense", -1m),
                ("ifrs:TaxExpenseOtherThanIncomeTaxExpense", -1m),
                ("tep:DepreciationAndAmortisationExpenseOther", -1m),
                ("tep:AmortisationExpenseRelatedToAcquisitions", -1m),
                ("tep:DepreciationRightOfUseAssetsRelatedToEmployeeBenefitsExpense", -1m),
                ("tep:DepreciationRightOfUseAssetsNotRelatedToEmployeeBenefitsExpense", -1m),
                ("ifrs:ImpairmentLossRecognisedInProfitOrLossGoodwill", -1m),
                ("ifrs:ExpenseFromSharebasedPaymentTransactionsWithEmployees", -1m),
                ("ifrs:OtherOperatingIncomeExpense", 1m)
            )
            .Block(
                "StatementOfCashFlows",
                "ifrs:CashFlowsFromUsedInOperationsBeforeChangesInWorkingCapital",
                ("ifrs:ProfitLossAttributableToOwnersOfParent", 1m),
                ("ifrs:ProfitLossAttributableToNoncontrollingInterests", 1m),
                ("ifrs:AdjustmentsForIncomeTaxExpense", 1m),
                ("tep:AdjustmentsForInterestExpenseOnLeaseLiabilities", 1m),
                ("ifrs:IncomeTaxesPaidRefundClassifiedAsOperatingActivities", -1m),
                ("ifrs:AdjustmentsForFinanceIncomeCost", -1m),
                (
                    "tep:AdjustmentsToReconcileProfitLossIncludingDepreciationAndAmortisationExpense",
                    1m
                )
            )
            .Company(
                "tep:AdjustmentsForInterestExpenseOnLeaseLiabilities",
                "Adjustments for interest expense on lease liabilities",
                under: ["AdjustmentsForInterestExpense"]
            )
            .Company(
                "tep:AdjustmentsToReconcileProfitLossIncludingDepreciationAndAmortisationExpense",
                "Adjustments to reconcile profit loss including depreciation and amortisation expense",
                under: ["AdjustmentsToReconcileProfitLossOtherThanChangesInWorkingCapital"],
                over:
                [
                    WithImpairment,
                    Impairment,
                    "AdjustmentsForLossesGainsOnDisposalOfNoncurrentAssets",
                    "AdjustmentsForSharebasedPayments",
                ]
            )
            .Company(
                "tep:AmortisationExpenseRelatedToAcquisitions",
                "Amortisation expense related to acquisitions",
                under: ["DepreciationAndAmortisationExpense"]
            )
            .Company(
                "tep:DepreciationAndAmortisationExpenseOther",
                "Depreciation and amortisation expense, other",
                under: ["DepreciationAndAmortisationExpense"]
            )
            .Company(
                "tep:DepreciationRightOfUseAssetsNotRelatedToEmployeeBenefitsExpense",
                "Depreciation, right-of-use assets not related to employee benefits expense",
                under: ["DepreciationRightofuseAssets"]
            )
            .Company(
                "tep:DepreciationRightOfUseAssetsRelatedToEmployeeBenefitsExpense",
                "Depreciation, right-of-use assets related to employee benefits expense",
                under: ["DepreciationRightofuseAssets"]
            )
            .Company(
                "tep:EmployeeExpensenseExcludingSharebasedPaymentTransactions",
                "Employee expensense excluding sharebased payment transactions",
                under: ["EmployeeBenefitsExpense"]
            )
            .V("ifrs:AdjustmentsForFinanceIncomeCost", -197, -199)
            .V("ifrs:AdjustmentsForIncomeTaxExpense", 289, 346)
            .V("ifrs:CashFlowsFromUsedInOperationsBeforeChangesInWorkingCapital", 1562, 1710)
            .V("ifrs:ExpenseFromSharebasedPaymentTransactionsWithEmployees", 77, 91)
            .V("ifrs:ImpairmentLossRecognisedInProfitOrLossGoodwill", 97, 29)
            .V("ifrs:IncomeTaxesPaidRefundClassifiedAsOperatingActivities", 380, 366)
            .V("ifrs:OtherOperatingIncomeExpense", -22, -3)
            .V("ifrs:ProfitLossAttributableToNoncontrollingInterests", 0, 0)
            .V("ifrs:ProfitLossAttributableToOwnersOfParent", 497, 523)
            .V("ifrs:Revenue", 10209, 10280)
            .V("ifrs:RevenueFromGovernmentGrants", 12, 8)
            .V("ifrs:ServicesExpense", 1241, 1364)
            .V(
                "ifrs:ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod",
                0,
                1
            )
            .V("ifrs:TaxExpenseOtherThanIncomeTaxExpense", 40, 40)
            .V("tep:AdjustmentsForInterestExpenseOnLeaseLiabilities", 70, 61)
            .V(
                "tep:AdjustmentsToReconcileProfitLossIncludingDepreciationAndAmortisationExpense",
                889,
                947
            )
            .V("tep:AmortisationExpenseRelatedToAcquisitions", 218, 220)
            .V("tep:DepreciationAndAmortisationExpenseOther", 268, 293)
            .V("tep:DepreciationRightOfUseAssetsNotRelatedToEmployeeBenefitsExpense", 234, 249)
            .V("tep:DepreciationRightOfUseAssetsRelatedToEmployeeBenefitsExpense", 19, 17)
            .V("tep:EmployeeExpensenseExcludingSharebasedPaymentTransactions", 6950, 6901)
            .V(
                "tep:ProfitLossFromOperatingActivitiesAfterShareOfProfitLossOfAssociatesAndJointVenturesInOperatingActivity",
                1055,
                1082
            );

    private static CalculationReport UkFiler() =>
        Report(
                "03f28854-ffca-4f8d-b466-d296f27e3d3d",
                "2138003A3ISGQZBOWI83-20251231-GB",
                "2026-03-12",
                unit: "GBP"
            )
            .Block(
                "CashFlowStatement",
                "ifrs:CashFlowsFromUsedInOperationsBeforeChangesInWorkingCapital",
                ("hil:ProfitLossFromOperatingActivitiesClassifiedAsOperatingActivities", 1m),
                ("ifrs:AdjustmentsForSharebasedPayments", 1m),
                ("hil:AdjustmentsForGainLossOnDisposalOfInvestmentsInSubsidiaries", -1m),
                ("hil:AdjustmentsForGainsOnDisposalOfNonCurrentAssets", -1m),
                (
                    "hil:AdjustmentsForLossesGainsOnDisposalOfNonCurrentAssetsOrDisposalGroupsClassifiedAsHeldForSale",
                    1m
                ),
                ("hil:AdjustmentsForDepreciationPropertyPlantAndEquipment", 1m),
                ("ifrs:AdjustmentsForAmortisationExpense", 1m),
                ("hil:AdjustmentsForDepreciationRightOfUseAssets", 1m),
                ("hil:AdjustmentsForGainsLossesOnLeaseTermination", -1m),
                ("hil:AdjustmentsForGainLossOnLeaseModification", -1m),
                ("hil:AdjustmentsForReleaseOfAccruedContingentConsideration", -1m),
                ("hil:AdjustmentsForResearchAndDevelopmentExpense", 1m),
                (
                    "ifrs:AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss",
                    1m
                ),
                ("hil:AdjustmentsForFairValueGainsLossesAssetsHeldForSale", -1m)
            )
            .Company(
                "hil:AdjustmentsForDepreciationPropertyPlantAndEquipment",
                "Adjustments for depreciation, property, plant and equipment",
                under: ["AdjustmentsForDepreciationExpense"]
            )
            .Company(
                "hil:AdjustmentsForDepreciationRightOfUseAssets",
                "Adjustments for depreciation, right-of-use assets",
                under: ["AdjustmentsForDepreciationExpense"]
            )
            .Company(
                "hil:AdjustmentsForFairValueGainsLossesAssetsHeldForSale",
                "Adjustments for fair value gains (losses), assets held for sale",
                under: ["AdjustmentsForFairValueGainsLosses"]
            )
            .Company(
                "hil:AdjustmentsForGainLossOnDisposalOfInvestmentsInSubsidiaries",
                "Adjustments for gain (loss) on disposal of investments in subsidiaries",
                under:
                [
                    "AdjustmentsForGainLossOnDisposalOfInvestmentsInSubsidiariesJointVenturesAndAssociates",
                ]
            )
            .Company(
                "hil:AdjustmentsForGainLossOnLeaseModification",
                "Adjustments for gain (loss) on lease modification",
                under: ["AdjustmentsForReconcileProfitLoss"]
            )
            .Company(
                "hil:AdjustmentsForGainsLossesOnLeaseTermination",
                "Adjustments for gains (losses) on lease termination",
                under: ["AdjustmentsToReconcileProfitLossOtherThanChangesInWorkingCapital"]
            )
            .Company(
                "hil:AdjustmentsForGainsOnDisposalOfNonCurrentAssets",
                "Adjustments for gains on disposal of non-current assets",
                under: ["AdjustmentsForLossesGainsOnDisposalOfNoncurrentAssets"]
            )
            .Company(
                "hil:AdjustmentsForLossesGainsOnDisposalOfNonCurrentAssetsOrDisposalGroupsClassifiedAsHeldForSale",
                "Adjustments for losses (gains) on disposal of non-current assets or disposal groups classified as held for sale",
                under: ["AdjustmentsForLossesGainsOnDisposalOfNoncurrentAssets"]
            )
            .Company(
                "hil:AdjustmentsForReleaseOfAccruedContingentConsideration",
                "Adjustments for release of accrued contingent consideration",
                under: ["AdjustmentsToReconcileProfitLossOtherThanChangesInWorkingCapital"]
            )
            .Company(
                "hil:AdjustmentsForResearchAndDevelopmentExpense",
                "Adjustments for research and development expense",
                under: ["AdjustmentsToReconcileProfitLossOtherThanChangesInWorkingCapital"]
            )
            .Company(
                "hil:ProfitLossFromOperatingActivitiesClassifiedAsOperatingActivities",
                "Profit (loss) from operating activities, classified as operating activities",
                under: ["ProfitLossFromOperatingActivities"]
            )
            .V("hil:AdjustmentsForDepreciationPropertyPlantAndEquipment", 20.5m, 20.8m)
            .V("hil:AdjustmentsForDepreciationRightOfUseAssets", 10.1m, 10.4m)
            .V("hil:AdjustmentsForFairValueGainsLossesAssetsHeldForSale", 0, -3.1m)
            .V("hil:AdjustmentsForGainLossOnDisposalOfInvestmentsInSubsidiaries", -0.4m, 0)
            .V("hil:AdjustmentsForGainLossOnLeaseModification", 0.6m, 0)
            .V("hil:AdjustmentsForGainsLossesOnLeaseTermination", 0, 0.6m)
            .V("hil:AdjustmentsForGainsOnDisposalOfNonCurrentAssets", 0.4m, 0.4m)
            .V(
                "hil:AdjustmentsForLossesGainsOnDisposalOfNonCurrentAssetsOrDisposalGroupsClassifiedAsHeldForSale",
                0,
                0.2m
            )
            .V("hil:AdjustmentsForReleaseOfAccruedContingentConsideration", 0, 1.7m)
            .V("hil:AdjustmentsForResearchAndDevelopmentExpense", -0.2m, -0.5m)
            .V(
                "hil:ProfitLossFromOperatingActivitiesClassifiedAsOperatingActivities",
                120.1m,
                115.4m
            )
            .V("ifrs:AdjustmentsForAmortisationExpense", 12.1m, 11.1m)
            .V(
                "ifrs:AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss",
                14.7m,
                14.0m
            )
            .V("ifrs:AdjustmentsForSharebasedPayments", 2.9m, 3.4m)
            .V("ifrs:CashFlowsFromUsedInOperationsBeforeChangesInWorkingCapital", 179.6m, 175.2m);

    private static CalculationReport Kesko() =>
        Report(
                "1a6bcd6c-e614-4fd7-9ad0-19d37bb787b4",
                "549300IX9N4XJ8WD8N79-20251231-FI",
                "2026-02-18"
            )
            .Block(
                "StatementofcomprehensiveincomeprofitorlossbyfunctionofexpenseStatement",
                "ifrs:ProfitLossFromOperatingActivities",
                ("ifrs:RevenueFromContractsWithCustomers", 1m),
                ("ifrs:DepreciationRightofuseAssets", -1m),
                ("ifrs:OtherIncome", 1m),
                ("ifrs:EmployeeBenefitsExpense", -1m),
                ("ifrs:ShareOfProfitLossOfJointVenturesAccountedForUsingEquityMethod", 1m),
                ("ifrs:OtherExpenseByNature", -1m),
                ("kesko:DepreciationAmortisationAndImpairmentCharges", -1m),
                ("ifrs:RawMaterialsAndConsumablesUsed", -1m),
                ("ifrs:ChangesInInventoriesOfFinishedGoodsAndWorkInProgress", -1m)
            )
            .Block(
                "StatementofcashflowsdirectmethodStatement",
                "kesko:AdjustmentsToCashFlowsInOperatingActivities",
                ("ifrs:AdjustmentsForInterestExpense", 1m),
                ("ifrs:OtherAdjustmentsToReconcileProfitLoss", 1m),
                ("kesko:DepreciationAccordingToPlanAdjustment", 1m),
                ("ifrs:AdjustmentsForFinanceIncomeCost", -1m),
                ("kesko:DepreciationAndImpairmentForRightOfUseAssets", 1m)
            )
            .Company(
                "kesko:AdjustmentsToCashFlowsInOperatingActivities",
                "Adjustments to cash flows in operating activities",
                under: ["AdjustmentsForReconcileProfitLoss"]
            )
            .Company(
                "kesko:DepreciationAccordingToPlanAdjustment",
                "Depreciation According To Plan Adjustment",
                under: [Plain]
            )
            .Company(
                "kesko:DepreciationAmortisationAndImpairmentCharges",
                "Depreciation, Amortisation And Impairment Charges",
                under: [ExpenseWithImpairment]
            )
            .Company(
                "kesko:DepreciationAndImpairmentForRightOfUseAssets",
                "Depreciation And Impairment For Right Of Use Assets",
                under: [Plain]
            )
            .V("ifrs:AdjustmentsForFinanceIncomeCost", -36m, -33.1m)
            .V("ifrs:AdjustmentsForInterestExpense", 89.4m, 78.6m)
            .V("ifrs:ChangesInInventoriesOfFinishedGoodsAndWorkInProgress", -36.3m, 21.6m)
            .V("ifrs:DepreciationRightofuseAssets", 359.1m, 375.5m)
            .V("ifrs:EmployeeBenefitsExpense", 911.9m, 842.5m)
            .V("ifrs:OtherAdjustmentsToReconcileProfitLoss", -16.8m, 22.2m)
            .V("ifrs:OtherExpenseByNature", 685.8m, 684.5m)
            .V("ifrs:OtherIncome", 999.4m, 994.6m)
            .V("ifrs:ProfitLossFromOperatingActivities", 631.3m, 579.5m)
            .V("ifrs:RawMaterialsAndConsumablesUsed", 10702.7m, 10184.1m)
            .V("ifrs:RevenueFromContractsWithCustomers", 12474.7m, 11920.1m)
            .V("ifrs:ShareOfProfitLossOfJointVenturesAccountedForUsingEquityMethod", 19.5m, 20.9m)
            .V("kesko:AdjustmentsToCashFlowsInOperatingActivities", 693.1m, 716.9m)
            .V("kesko:DepreciationAccordingToPlanAdjustment", 225.5m, 207.4m)
            .V("kesko:DepreciationAmortisationAndImpairmentCharges", 239.1m, 247.9m)
            .V("kesko:DepreciationAndImpairmentForRightOfUseAssets", 359.1m, 375.5m);

    private const string ExpenseWithImpairment =
        "DepreciationAmortisationAndImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss";

    private static CalculationReport Abrdn() =>
        Report(
                "56abcd6d-1ab2-4090-82e0-fc1201edb79e",
                "549300WLM3FEM11HGM23-20251231-GB",
                "2026-03-05",
                unit: "GBP"
            )
            .Block(
                "Consolidatedincomestatement",
                "abrdnplc:TotalAdministrativeAndOtherExpenses",
                ("ifrs:ExpenseOfRestructuringActivities", 1m),
                (
                    "abrdnplc:ImpairmentOfIntangiblesAcquiredInBusinessCombinationsAndThroughThePurchaseOfCustomerContracts",
                    1m
                ),
                (
                    "abrdnplc:AmortisationOfIntangiblesAcquiredInBusinessCombinationsAndThroughThePurchaseOfCustomerContracts",
                    1m
                ),
                ("ifrs:EmployeeBenefitsExpense", 1m),
                ("abrdnplc:OtherAdministrativeExpenses", 1m)
            )
            .Company(
                "abrdnplc:AmortisationOfIntangiblesAcquiredInBusinessCombinationsAndThroughThePurchaseOfCustomerContracts",
                "Amortisation of intangibles acquired in business combinations and through the purchase of customer contracts",
                under: [ExpenseWithImpairment]
            )
            .Company(
                "abrdnplc:ImpairmentOfIntangiblesAcquiredInBusinessCombinationsAndThroughThePurchaseOfCustomerContracts",
                "Impairment of intangibles acquired in business combinations and through the purchase of customer contracts",
                under: [ExpenseWithImpairment]
            )
            .Company(
                "abrdnplc:OtherAdministrativeExpenses",
                "Other administrative expenses",
                under: ["OtherExpenseByNature"]
            )
            .V(
                "abrdnplc:AmortisationOfIntangiblesAcquiredInBusinessCombinationsAndThroughThePurchaseOfCustomerContracts",
                102,
                120
            )
            .V(
                "abrdnplc:ImpairmentOfIntangiblesAcquiredInBusinessCombinationsAndThroughThePurchaseOfCustomerContracts",
                16,
                9
            )
            .V("abrdnplc:OtherAdministrativeExpenses", 513, 574)
            .V("abrdnplc:TotalAdministrativeAndOtherExpenses", 1232, 1313)
            .V("ifrs:EmployeeBenefitsExpense", 495, 510)
            .V("ifrs:ExpenseOfRestructuringActivities", 106, 100);

    // THG's FY2023 report, filed 1 May 2024: adjusted EBITDA on the income statement adds back depreciation and two
    // amortisation lines, 95.113, 68.829 and 50.543 for 2023 (214.485) and 94.191, 58.581 and 50.394 for 2022 (203.166).
    private static CalculationReport Thg2023() =>
        new CalculationReport(
            new Guid("9b530594-90ad-4c9c-a706-5cf8ae809e29"),
            "21380066N3SV9O8IDP37-20231231-GB",
            "2024-05-01",
            "GBP",
            Million,
            years: [2023, 2022]
        )
            .Block(
                "StatementOfComprehensiveIncome",
                "thgplc:AdjustedEBITDA",
                ("ifrs:ProfitLossFromOperatingActivities", 1m),
                ("ifrs:DepreciationExpense", 1m),
                ("thgplc:Amortisation", 1m),
                ("thgplc:AmortisationOfAcquiredIntangibles", 1m),
                ("ifrs:ExpenseFromSharebasedPaymentTransactionsWithEmployees", 1m),
                ("thgplc:AdjustedItemsCash", 1m),
                ("thgplc:AdjustedItemsNonCash", 1m),
                ("thgplc:OtherOperatingExpenseNonCashLossOnDisposalFreeholdAssets", 1m)
            )
            .Company("thgplc:Amortisation", "Amortisation", under: ["AmortisationExpense"])
            .Company(
                "thgplc:AmortisationOfAcquiredIntangibles",
                "Amortisation of acquired intangibles",
                under: ["AmortisationExpense"]
            )
            .Company(
                "thgplc:AdjustedItemsCash",
                "Adjusted items - cash",
                under: ["OperatingExpense"]
            )
            .Company(
                "thgplc:AdjustedItemsNonCash",
                "Adjusted items – non-cash",
                under: ["OperatingExpense"]
            )
            .Company(
                "thgplc:OtherOperatingExpenseNonCashLossOnDisposalFreeholdAssets",
                "Other operating expense – non-cash loss on disposal freehold",
                under: ["OperatingExpense"]
            )
            .V("thgplc:AdjustedEBITDA", 114.106m, 64.114m)
            .V("ifrs:ProfitLossFromOperatingActivities", -185.393m, -495.565m)
            .V("ifrs:DepreciationExpense", 95.113m, 94.191m)
            .V("thgplc:Amortisation", 68.829m, 58.581m)
            .V("thgplc:AmortisationOfAcquiredIntangibles", 50.543m, 50.394m)
            .V("ifrs:ExpenseFromSharebasedPaymentTransactionsWithEmployees", 16.723m, 10.734m)
            .V("thgplc:AdjustedItemsCash", 15.824m, 40.09m)
            .V("thgplc:AdjustedItemsNonCash", 34.803m, 305.689m)
            .V("thgplc:OtherOperatingExpenseNonCashLossOnDisposalFreeholdAssets", 17.664m, 0m);

    // THG's FY2024 report, filed 7 May 2025, after the demerger: its block re-presents 2023 for the continuing business
    // with the same lines, 24.059, 21.005 and 48.953 (94.017), as its income statement re-presents 2023's revenue
    // (1,879.866 against 2,045.378 first reported).
    private static CalculationReport Thg2024(CalculationReport thg2023) =>
        new CalculationReport(
            new Guid("3e08dd89-1fec-4d07-ba15-331f9c4c379c"),
            "21380066N3SV9O8IDP37-20241231-GB",
            "2025-05-07",
            "GBP",
            Million,
            thg2023.IssuerId,
            years: [2024, 2023]
        )
            .SharingConcepts(thg2023)
            .Block(
                "StatementOfComprehensiveIncome",
                "thgplc:PostdemergerAdjustedEBITDA",
                ("ifrs:ProfitLossFromOperatingActivities", 1m),
                ("ifrs:DepreciationExpense", 1m),
                ("thgplc:Amortisation", 1m),
                ("thgplc:AmortisationOfAcquiredIntangibles", 1m),
                ("ifrs:ExpenseFromSharebasedPaymentTransactionsWithEmployees", 1m),
                ("thgplc:AdjustedItemsCash", 1m),
                ("thgplc:AdjustedItemsNonCash", 1m),
                ("thgplc:AdjustedItemsNonCashImpairment", 1m),
                ("thgplc:EBITDAOnDiscontinuedCategories", 1m)
            )
            .Company("thgplc:Amortisation", "Amortisation", under: ["AmortisationExpense"])
            .Company(
                "thgplc:AmortisationOfAcquiredIntangibles",
                "Amortisation of acquired intangibles",
                under: ["AmortisationExpense"]
            )
            .Company(
                "thgplc:AdjustedItemsCash",
                "Adjusted items - cash",
                under: ["OperatingExpense"]
            )
            .Company(
                "thgplc:AdjustedItemsNonCash",
                "Adjusted items – non-cash",
                under: ["OperatingExpense"]
            )
            .Company(
                "thgplc:AdjustedItemsNonCashImpairment",
                "Adjusted items – non-cash impairment",
                under: ["OperatingExpense"]
            )
            .Company(
                "thgplc:EBITDAOnDiscontinuedCategories",
                "EBITDA on discontinued categories",
                under: ["ProfitLossFromOperatingActivities"]
            )
            .V("thgplc:PostdemergerAdjustedEBITDA", 92.086m, 111.258m)
            .V("ifrs:ProfitLossFromOperatingActivities", -147.895m, -39.232m)
            .V("ifrs:DepreciationExpense", 24.824m, 24.059m)
            .V("thgplc:Amortisation", 19.88m, 21.005m)
            .V("thgplc:AmortisationOfAcquiredIntangibles", 45.506m, 48.953m)
            .V("ifrs:ExpenseFromSharebasedPaymentTransactionsWithEmployees", 16.579m, 16.723m)
            .V("thgplc:AdjustedItemsCash", 24.547m, 10.445m)
            .V("thgplc:AdjustedItemsNonCash", 42.44m, 21.162m)
            .V("thgplc:AdjustedItemsNonCashImpairment", 57.466m, 0m)
            .V("thgplc:EBITDAOnDiscontinuedCategories", 8.739m, 8.143m);

    private static FinancialFact Year(IEnumerable<FinancialFact> sums, int year) =>
        sums.Should().ContainSingle(f => f.FiscalYear == year).Subject;

    // A later report that re-presents a year with the lines its own report adds decides that year, as the latest filing
    // decides every restated figure: THG's 2023 charge then sits on the basis of the 2023 revenue it is served beside,
    // never on the pre-demerger one. The earlier report keeps the year only it states.
    [Fact]
    public void Sums_ThgYearRepresentedWithTheSameLines_ReadsTheLatestFiling()
    {
        var thg2023 = Thg2023();
        var thg2024 = Thg2024(thg2023);

        var sums = thg2023.DepreciationSums(thg2024);

        Year(sums, 2023).Value.Should().Be(94.017m * Million);
        Year(sums, 2023).DocumentId.Should().Be(thg2024.DocumentId);
        Year(sums, 2022).Value.Should().Be(203.166m * Million);
        Year(sums, 2024).Value.Should().Be(90.21m * Million);
    }

    [Fact]
    public void Sums_SchneiderPlainAddBackBesideAnImpairmentAddBackBelowTheStatedOne_SumsIncludingImpairment()
    {
        var sums = Schneider().DepreciationSums();

        sums.Should().HaveCount(2);
        var fy2025 = Year(sums, 2025);
        fy2025.Value.Should().Be(1_705m * Million);
        fy2025.FinancialConceptId.Should().Be(DepreciationTotal.ImpairmentInclusiveSumConceptId);
        Year(sums, 2024).Value.Should().Be(1_569m * Million);
    }

    [Fact]
    public void Sums_LegrandLinesUnderTheAddBackThatIncludesImpairment_SumsIncludingImpairment()
    {
        var sums = Legrand().DepreciationSums();

        var fy2025 = Year(sums, 2025);
        fy2025.Value.Should().Be(409.1m * Million);
        fy2025.FinancialConceptId.Should().Be(DepreciationTotal.ImpairmentInclusiveSumConceptId);
    }

    [Fact]
    public void Sums_SafranStatesTheCharge_GivesNone()
    {
        Safran().DepreciationSums().Should().BeEmpty();
    }

    [Fact]
    public void Sums_WoltersKluwerStatesTheLineThatIncludesImpairment_GivesNone()
    {
        WoltersKluwer().DepreciationSums().Should().BeEmpty();
    }

    // The income statement block ranks ahead of the cash-flow block, which ties too and would give 10.625M including
    // the 3.274M impairment add-back.
    [Fact]
    public void Sums_EmgsIncomeStatementBlock_SumsPlainAheadOfTheCashFlowBlock()
    {
        var sums = Emgs().DepreciationSums();

        var fy2025 = Year(sums, 2025);
        fy2025.Value.Should().Be(6_525_000m);
        fy2025.FinancialConceptId.Should().Be(DepreciationTotal.ConceptId);
        fy2025.Unit.Should().Be("USD");
        Year(sums, 2024).Value.Should().Be(6_537_000m);
    }

    [Fact]
    public void Sums_TeleperformanceIncomeStatementLines_SumsPlain()
    {
        var sums = Teleperformance().DepreciationSums();

        var fy2025 = Year(sums, 2025);
        fy2025.Value.Should().Be(739m * Million);
        fy2025.FinancialConceptId.Should().Be(DepreciationTotal.ConceptId);
        Year(sums, 2024).Value.Should().Be(779m * Million);
    }

    // The 14.7M impairment add-back beside the lines covers the impairment the report states, which is none: the
    // tied block proves nothing else is added back beside the parts.
    [Fact]
    public void Sums_UkCashFlowLinesBesideAnImpairmentAddBackAndNoStatedImpairment_SumsPlain()
    {
        var sums = UkFiler().DepreciationSums();

        var fy2025 = Year(sums, 2025);
        fy2025.Value.Should().Be(42.7m * Million);
        fy2025.FinancialConceptId.Should().Be(DepreciationTotal.ConceptId);
        fy2025.Unit.Should().Be("GBP");
        Year(sums, 2024).Value.Should().Be(42.3m * Million);
    }

    // Made up: the UK filer also states 20M of property, plant and equipment impairment in a note line outside its
    // blocks, more than the 14.7M its cash-flow block adds back beside the parts, so the parts may hold the rest.
    [Fact]
    public void Sums_ImpairmentStatedOutsideTheBlocksAboveTheAddBack_SumsIncludingImpairment()
    {
        var report = UkFiler()
            .StatementLine(
                "hil:ImpairmentOfPropertyPlantAndEquipment",
                "Impairment of property, plant and equipment",
                under: ["ImpairmentLossRecognisedInProfitOrLossPropertyPlantAndEquipment"]
            )
            .V("hil:ImpairmentOfPropertyPlantAndEquipment", 20, null);

        var fy2025 = Year(report.DepreciationSums(), 2025);

        fy2025.FinancialConceptId.Should().Be(DepreciationTotal.ImpairmentInclusiveSumConceptId);
        fy2025.Value.Should().Be(57.4m * Million);
    }

    // Made up: a cash-flow block that adds back depreciation and amortisation with no impairment line beside them, and
    // a report that states no impairment. The parts may hold the impairment, so the sum includes it.
    [Fact]
    public void Sums_CashFlowLinesWithNoImpairmentAddBack_SumsIncludingImpairment()
    {
        var report = Report(
                "22222222-3333-4444-8555-666666666666",
                Constructed,
                "2026-03-12",
                unit: "GBP"
            )
            .Block(
                "CashFlowStatement",
                "ifrs:CashFlowsFromUsedInOperationsBeforeChangesInWorkingCapital",
                ("ifrs:ProfitLoss", 1m),
                ("made:AdjustmentsForDepreciation", 1m),
                ("ifrs:AdjustmentsForAmortisationExpense", 1m)
            )
            .Company(
                "made:AdjustmentsForDepreciation",
                "Adjustments for depreciation",
                under: ["AdjustmentsForDepreciationExpense"]
            )
            .V("ifrs:CashFlowsFromUsedInOperationsBeforeChangesInWorkingCapital", 142.7m)
            .V("ifrs:ProfitLoss", 100m)
            .V("made:AdjustmentsForDepreciation", 30m)
            .V("ifrs:AdjustmentsForAmortisationExpense", 12.7m);

        var fy2025 = Year(report.DepreciationSums(), 2025);

        fy2025.FinancialConceptId.Should().Be(DepreciationTotal.ImpairmentInclusiveSumConceptId);
        fy2025.Value.Should().Be(42.7m * Million);
    }

    // Both blocks tie: the income statement's line that includes impairment gives 598.2M ahead of the cash-flow block's
    // 584.6M, whose right-of-use line is named for impairment.
    [Fact]
    public void Sums_KeskoLineThatIncludesImpairment_SumsIncludingImpairment()
    {
        var sums = Kesko().DepreciationSums();

        var fy2025 = Year(sums, 2025);
        fy2025.Value.Should().Be(598.2m * Million);
        fy2025.FinancialConceptId.Should().Be(DepreciationTotal.ImpairmentInclusiveSumConceptId);
    }

    [Fact]
    public void Sums_AbrdnBlockWithNoDepreciationPart_GivesNone()
    {
        Abrdn().DepreciationSums().Should().BeEmpty();
    }

    // Made up: the Kesko income statement block with another figure off by more than the tolerance.
    [Fact]
    public void Sums_BlockThatDoesNotTie_GivesNone()
    {
        var kesko = Kesko();
        var parent = kesko.Facts.Single(f =>
            f.FinancialConceptId == kesko.Id("ifrs:ProfitLossFromOperatingActivities")
            && f.FiscalYear == 2025
        );
        parent.Value += 5m * Million;
        var cashFlowParent = kesko.Facts.Single(f =>
            f.FinancialConceptId == kesko.Id("kesko:AdjustmentsToCashFlowsInOperatingActivities")
            && f.FiscalYear == 2025
        );
        cashFlowParent.Value += 5m * Million;

        Year(kesko.DepreciationSums(), 2024).Value.Should().Be(623.4m * Million);
        kesko.DepreciationSums().Should().ContainSingle();
    }

    // Made up: the Teleperformance income statement beside a newer report, filed a year on, that restates 2025 with
    // other parts and another total. The older report's other year then has no sum, since the company changed what its
    // lines hold, and the newer report's years stand.
    [Fact]
    public void Sums_NewerReportRestatesAYearWithOtherParts_LeavesTheOlderReportsYearsEmpty()
    {
        var older = Teleperformance();
        var newer = new CalculationReport(
            new Guid("11111111-2222-4333-8444-555555555555"),
            Constructed,
            "2027-03-19",
            "EUR",
            Million,
            older.IssuerId,
            years: [2026, 2025]
        )
            .Block(
                "IncomeStatement",
                "tep:Operating",
                ("tep:Other", 1m),
                ("tep:Depreciation", -1m),
                ("tep:Amortisation", -1m)
            )
            .Company("tep:Depreciation", "Depreciation", under: ["DepreciationExpense"])
            .Company("tep:Amortisation", "Amortisation", under: ["AmortisationExpense"])
            .V("tep:Operating", 1000, 960)
            .V("tep:Other", 1500, 1400)
            .V("tep:Depreciation", 300, 240)
            .V("tep:Amortisation", 200, 200);

        var sums = older.DepreciationSums(newer);

        sums.Should().OnlyContain(f => f.DocumentId == newer.DocumentId);
        sums.Select(f => f.FiscalYear).Should().BeEquivalentTo([2026, 2025]);
        sums.Single(f => f.FiscalYear == 2025).Value.Should().Be(440m * Million);
    }

    // Made up: a newer report that restates 2025 with one line only proves no sum of its own, so it does not show the
    // company changed what its lines hold, and 2024 keeps the older report's sum while 2025 has none.
    [Fact]
    public void Sums_NewerReportRestatesAYearWithNoSumOfItsOwn_KeepsTheOlderReportsOtherYear()
    {
        var older = Teleperformance();
        var newer = new CalculationReport(
            new Guid("11111111-2222-4333-8444-555555555555"),
            Constructed,
            "2027-03-19",
            "EUR",
            Million,
            older.IssuerId,
            years: [2026, 2025]
        )
            .Block("IncomeStatement", "tep:Operating", ("tep:Other", 1m), ("tep:Depreciation", -1m))
            .Company("tep:Depreciation", "Depreciation", under: ["DepreciationExpense"])
            .V("tep:Operating", 1000, 1000)
            .V("tep:Other", 1700, 1739)
            .V("tep:Depreciation", 700, 739);

        var sums = older.DepreciationSums(newer);

        sums.Should().ContainSingle().Which.FiscalYear.Should().Be(2024);
        sums[0].DocumentId.Should().Be(older.DocumentId);
    }
}
