namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>The funds a passage speaks of, in a filing that declares the funds it covers.</summary>
/// <param name="Names">
/// As the filing names them, in the order they come up. Empty when the passage is shared by the filing's funds or could
/// not be told apart.
/// </param>
/// <param name="InPart">Whether some of the passage belongs to no fund that is named.</param>
public sealed record PassageFunds(IReadOnlyList<string> Names, bool InPart)
{
    /// <summary>What to print beside the passage.</summary>
    public string Label =>
        Names.Count == 0
            ? "not tied to one fund"
            : string.Join("; ", Names) + (InPart ? " (in part)" : string.Empty);
}
