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

    public static readonly IReadOnlyList<AnchoredStandIn> All =
    [
        CapitalExpenditures,
        SharesOutstanding,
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
