namespace Equibles.CommonStocks.BusinessLogic.Merge;

/// <summary>Merge rules for the open-source tables that hold an issuer key, and for those that hold a listing key.</summary>
public static class CommonEquityReferenceRules
{
    /// <summary>Applied when a successor fold joins two listings of one ticker: observations of one day keep the survivor's row.</summary>
    public static IReadOnlyList<EquityReferenceRule> Listings { get; } =
    [
        new("EquityDailyStockPrice")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        new("DailyShortVolume")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        new("ShortInterest")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        new("FailToDeliver")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        new("OffExchangeVolume")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        new("LatestDelayedTrade")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        new("EquityListingTickerAlias")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        new("EquityListingSymbolStart")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        // The joined series can have another first price, so any start on it is found and confirmed again.
        // The fold itself carries what a dropped duplicate still owed.
        new("EquityListingFundSymbolStart")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
            SurvivorResets = ["ConfirmedAt"],
        },
        new("EquityListingCompanySymbolStart")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
            SurvivorResets = ["ConfirmedAt"],
        },
        // A preview of the rows each listing held before the fold; the next daily check lists them again.
        new("EquityListingCompanySymbolRows") { DropRetired = true },
        new("EquityListingFormerSymbol")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        // The fold unions any owed coverage range from a dropped duplicate onto the survivor first.
        new("FinraListingCoverage")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        new("EquityIssuerPresentation") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        // A ranking row is derived from holdings; the next rebuild of its quarter sums both listings.
        new("StockQuarterlyRankingActivity")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        // The owner trigger forbids re-pointing a recorded corporate action, so one follows by re-insertion
        // under the survivor listing; an action already recorded there for the same date stands.
        new("CashDividend")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            Reinsert = true,
            RecordRemaps = false,
        },
        // One source's refused statement of one day is the same refusal; the survivor's stands.
        new("CashDividendRefusal")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            RecordRemaps = false,
        },
        new("StockSplit")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            Reinsert = true,
            RecordRemaps = false,
            ReinsertResets =
            [
                "ShareCountEvidence",
                "ShareCountEvidenceAsOf",
                "ShareCountEvidenceTime",
                "PerShareEvidence",
                "PerShareEvidenceAsOf",
                "PerShareEvidenceTime",
                "DepositaryRatioOnly",
                "PriceHistoryEvidence",
                "PriceHistoryEvidenceFrom",
                "PriceHistoryEvidenceTo",
                "PriceHistoryEvidenceTime",
            ],
            SurvivorResets =
            [
                "PriceHistoryEvidence",
                "PriceHistoryEvidenceFrom",
                "PriceHistoryEvidenceTo",
                "PriceHistoryEvidenceTime",
            ],
        },
        // A reconciliation cursor names its last listing without a foreign key.
        new("CorporateActionPriceReconciliationCursor"),
    ];

    public static IReadOnlyList<EquityReferenceRule> All { get; } =
    [
        // Facts left after the withdrawn sources are a second governing source beside the survivor's own; the
        // merge manager lifts the refusal when the survivor holds none, so the retired issuer's follow it.
        new("FinancialFact") { RefuseAnyRow = true, ReportFigures = true },
        // Issuer-scoped observations of another venue would join the survivor's price series.
        new("UnattributedDailyStockPrice") { RefuseAnyRow = true },
        // Listing-bound actions are re-inserted once their security belongs to the survivor; issuer-level
        // actions would join the survivor's share-count restatement, so they refuse.
        new("CashDividend") { Reinsert = true, RefuseRowsWithout = "EquityListingId" },
        new("CashDividendRefusal"),
        // The filing verdicts were judged against the retired issuer's filings and the price-history verdict
        // against the listing as it was held then, so all three are judged again.
        new("StockSplit")
        {
            Reinsert = true,
            RefuseRowsWithout = "EquityListingId",
            ReinsertResets =
            [
                "ShareCountEvidence",
                "ShareCountEvidenceAsOf",
                "ShareCountEvidenceTime",
                "PerShareEvidence",
                "PerShareEvidenceAsOf",
                "PerShareEvidenceTime",
                "DepositaryRatioOnly",
                "PriceHistoryEvidence",
                "PriceHistoryEvidenceFrom",
                "PriceHistoryEvidenceTo",
                "PriceHistoryEvidenceTime",
            ],
        },
        // Per-issuer state and evidence the survivor already keeps for the same company.
        new("EquityIssuerPresentation") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        new("CompanyFilingSyncState") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        new("FinancialFactsSyncStatus") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        new("BalanceSheetJudgementState") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        // A refusal of the same filing's fact is the same refusal; the survivor's stands.
        new("FinancialFactRefusal") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        new("EquityIssuerTickerEvidence") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        new("HoldingLabelConvergenceState") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        // A presence mask is derived from holdings; the next rebuild of each quarter restores a dropped bit.
        // Which annual report's subsidiary list is in use is state of one issuer; the survivor's own stands.
        new("GovernmentSubcontractOwnerList")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
        },
        new("HolderStockPresence") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        // Cost slots, signals and overlap peers are derived the same way and rebuilt with their quarter.
        new("HolderPositionCostBasis") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        new("StockQuarterlyHolderSignals") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        new("StockQuarterlyHolderOverlap") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        new("StockQuarterlyRankingActivity")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
        },
        // A book carries the revision of its own issuer's positions, a count per issuer: moved, it could match the
        // survivor's count and be served, or exceed it, which the builder never overwrites.
        new("Stock13FQuarterSummary") { DropRetired = true },
        // Verdicts weigh all of an issuer's numbers against its main share, so the survivor's are judged again.
        new("CusipHandoverVerdict") { DropRetired = true },
        // Candidates are found again from what the survivor holds; the evidence about a number names no issuer.
        new("CusipHandoverCandidate") { DropRetired = true },
        // What a filing states about an exchange of shares stays true of the same company.
        new("CusipReorgExchangeEvidence") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        // Of two rows for one number the survivor's stays, unless only the retired issuer's is watched. The
        // quarters of the row that goes are deleted with it.
        new("LateCusipSeries")
        {
            OnCollision = EquityReferenceCollision.KeepSurvivor,
            PreferRetiredWhere = "\"IsActive\"",
        },
        // When the sweep last looked at an issuer; the survivor is looked at again within a day.
        new("RestatedRevenueCheck") { DropRetired = true },
        new("HoldingsLateRecoveryFiling") { OnCollision = EquityReferenceCollision.KeepSurvivor },
        new("HoldingsCusipRescan"),
        // The company a replaced line's claim was proved for, held without a foreign key: the claim answers only while its
        // successor listing belongs to that company, so it follows both.
        new("EquityListingSuccession"),
        // A subcontract pair names its prime and its subcontractor without foreign keys, as a party names the company
        // it resolved to; each follows its company.
        new("GovernmentSubcontract"),
        new("GovernmentSubcontractParty"),
        // A collision here means two records disagree about the same filing or listing; an operator decides.
        new("EquityListingRetirementEvidence"),
        // The filing may move too, but its cover was read for the retired issuer.
        new("IssuerSecurityRegistration")
        {
            MoveResets = ["FullTitleDocumentId", "FullTitleXbrlContentId"],
        },
        new("InstitutionalHolding"),
        new("StockQuarterlyActivity"),
        new("StockQuarterlyActivityCombined"),
        new("StockQuarterlyListingActivity"),
    ];
}
