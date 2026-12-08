namespace Equibles.Holdings.Data.Models;

/// <summary>
/// The <see cref="HolderListChange"/> keys and the tables whose triggers bump them; the migration
/// that installs the triggers spells the same names.
/// </summary>
public static class HolderListChangeKeys
{
    /// <summary>HolderRollup and FundSeriesHolderLink, replaced together by the links refresh.</summary>
    public const string Links = "holder_links";

    /// <summary>InstitutionalHolderProfile.</summary>
    public const string Profiles = "holder_profiles";

    /// <summary>HolderSuccession.</summary>
    public const string Successions = "holder_successions";

    /// <summary>HolderQuarterlyMetrics: books, style bands and the newest measured quarter.</summary>
    public const string Metrics = "holder_metrics";

    /// <summary>NportFiling, NportHolding and FundSeries.</summary>
    public const string Nport = "nport";

    /// <summary>Every installed trigger's name starts with this.</summary>
    public const string TriggerPrefix = "HolderListChange_";

    /// <summary>How many triggers the migration installs.</summary>
    public const int TriggerCount = 8;
}
