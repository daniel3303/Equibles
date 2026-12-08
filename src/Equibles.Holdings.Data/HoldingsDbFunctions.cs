namespace Equibles.Holdings.Data;

/// <summary>
/// Database functions the holdings reads compose into queries, mapped in
/// <see cref="HoldingsModuleConfiguration"/>. Each body is what the in-memory provider runs in
/// their place, so a value only compares with one computed by the same provider.
/// </summary>
public static class HoldingsDbFunctions
{
    /// <summary>
    /// PostgreSQL's <c>hashtextextended</c>: a 64-bit hash of the text under the seed. Out of
    /// PostgreSQL it is a seeded FNV-1a over the UTF-16 code units.
    /// </summary>
    public static long HashText(string value, long seed)
    {
        var hash = unchecked((ulong)seed ^ 14695981039346656037UL);
        foreach (var unit in value ?? string.Empty)
            hash = unchecked((hash ^ unit) * 1099511628211UL);
        return unchecked((long)hash);
    }
}
