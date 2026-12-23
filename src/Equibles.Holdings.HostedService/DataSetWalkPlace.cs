using System.Text.Json;

namespace Equibles.Holdings.HostedService;

/// <summary>
/// Where the bulk data set walk stands in its round: the data sets it asked for, so a restart asks
/// only for the rest. It holds for the import markers it was saved under and no others.
/// </summary>
internal sealed class DataSetWalkPlace
{
    public int ParserVersion { get; init; }

    /// <summary>
    /// The ids of the import markers present at the save. A CUSIP rescan deletes the markers and
    /// their replacements get new ids, so a missing id shows a rescan by any process, including one
    /// of a release that does not know this place.
    /// </summary>
    public HashSet<Guid> Markers { get; set; } = [];

    /// <summary>The data sets asked for, whatever came of it.</summary>
    public HashSet<string> Asked { get; init; } = [];

    /// <summary>Those that failed and are tried once more at the end of the walk, oldest first.</summary>
    public List<string> Failed { get; init; } = [];

    /// <summary>
    /// The saved place, or a new one when it does not hold any more. One saved under no marker at
    /// all could not show a rescan, so it never holds.
    /// </summary>
    public static DataSetWalkPlace Resume(string saved, HashSet<Guid> markers, int parserVersion)
    {
        var place = saved == null ? null : JsonSerializer.Deserialize<DataSetWalkPlace>(saved);
        return
            place?.ParserVersion == parserVersion
            && place.Markers.Count > 0
            && place.Markers.IsSubsetOf(markers)
            ? place
            : new DataSetWalkPlace { ParserVersion = parserVersion, Markers = markers };
    }

    public string Write() => JsonSerializer.Serialize(this);
}
