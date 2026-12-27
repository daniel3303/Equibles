namespace Equibles.Holdings.HostedService;

/// <summary>
/// The steps of a <see cref="HoldingsScraperWorker"/> round. Each name keys stored progress, so it
/// never changes.
/// </summary>
internal static class HoldingsStepNames
{
    public const string CusipRescanMarker = "cusip-rescan-marker";
    public const string ReusedSymbolClaims = "reused-symbol-claims";
    public const string ListedCusipTransfer = "listed-cusip-transfer";
    public const string LabelConvergence = "label-convergence";
    public const string StaleHolderProfiles = "stale-holder-profiles";
    public const string StaleHolderLinks = "stale-holder-links";
    public const string DataSets = "data-sets";
    public const string CusipRescan = "cusip-rescan";
    public const string RealtimeReplay = "realtime-replay";
    public const string HolderIdentity = "holder-identity";
    public const string HolderFilerProfiles = "holder-filer-profiles";
    public const string HolderProfiles = "holder-profiles";
    public const string Form13FNotices = "form-13f-notices";
    public const string Form13FSubmissions = "form-13f-submissions";
    public const string ConfidentialGap = "confidential-gap";
    public const string HolderSuccessions = "holder-successions";
    public const string HolderLinks = "holder-links";
    public const string CoverageAudit = "coverage-audit";
    public const string SplitBasisRepair = "split-basis-repair";
    public const string FiledValueRepair = "filed-value-repair";
    public const string ValueRecalculation = "value-recalculation";
    public const string ImpossiblePositions = "impossible-positions";
    public const string FilingRollupTypes = "filing-rollup-types";
}
