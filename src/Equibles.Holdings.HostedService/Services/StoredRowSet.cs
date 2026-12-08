using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Whether a refresh's computed rows equal the stored ones, as a multiset over every mapped
/// column but those each generation stamps afresh (a generated id, a computed-at time). A refresh
/// writes nothing to a table whose rows are equal: any statement on a table the holder list's
/// change log watches, an empty delete included, drops every cached holder list.
/// </summary>
internal static class StoredRowSet
{
    public static bool Matches<T>(
        DbContext dbContext,
        IReadOnlyCollection<T> stored,
        IReadOnlyCollection<T> computed,
        params string[] ignored
    )
        where T : class
    {
        if (stored.Count != computed.Count)
            return false;
        var properties = dbContext
            .Model.FindEntityType(typeof(T))
            .GetProperties()
            .Where(property => !ignored.Contains(property.Name, StringComparer.Ordinal))
            .ToList();
        // A column with no CLR property cannot be compared, so the rows count as changed.
        if (properties.Any(property => property.PropertyInfo == null))
            return false;

        var remaining = new Dictionary<object[], int>(RowComparer.Instance);
        foreach (var row in stored)
        {
            var values = ValuesOf(row);
            remaining[values] = remaining.GetValueOrDefault(values) + 1;
        }
        foreach (var row in computed)
        {
            var values = ValuesOf(row);
            if (!remaining.TryGetValue(values, out var count) || count == 0)
                return false;
            remaining[values] = count - 1;
        }
        return true;

        object[] ValuesOf(T row) =>
            properties.Select(property => property.PropertyInfo.GetValue(row)).ToArray();
    }

    // Value equality per column: a decimal read back as 1.50 equals the 1.5 computed.
    private sealed class RowComparer : IEqualityComparer<object[]>
    {
        public static readonly RowComparer Instance = new();

        public bool Equals(object[] x, object[] y) => x.SequenceEqual(y);

        public int GetHashCode(object[] values)
        {
            var hash = new HashCode();
            foreach (var value in values)
                hash.Add(value);
            return hash.ToHashCode();
        }
    }
}
