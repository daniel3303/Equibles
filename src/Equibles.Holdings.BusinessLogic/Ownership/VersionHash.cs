using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>Content hashes that make up a cached holder list's version.</summary>
internal static class VersionHash
{
    public static string Of(IEnumerable<string> parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));

    /// <summary>A hash of the value's every public property, as JSON.</summary>
    public static string OfJson<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    /// <summary>
    /// A hash of each entity's scalar properties, navigations left out, so a lazily loaded entity
    /// hashes what it holds without loading more.
    /// </summary>
    public static string OfScalars<T>(IEnumerable<T> entities) =>
        Of(
            entities.Select(entity =>
                string.Join(
                    '|',
                    ScalarProperties(typeof(T))
                        .Select(property =>
                            Convert.ToString(
                                property.GetValue(entity),
                                CultureInfo.InvariantCulture
                            )
                        )
                )
            )
        );

    private static IEnumerable<PropertyInfo> ScalarProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property =>
                property.GetIndexParameters().Length == 0 && IsScalar(property.PropertyType)
            )
            .OrderBy(property => property.Name, StringComparer.Ordinal);

    private static bool IsScalar(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying.IsPrimitive
            || underlying.IsEnum
            || underlying == typeof(string)
            || underlying == typeof(decimal)
            || underlying == typeof(DateOnly)
            || underlying == typeof(DateTime)
            || underlying == typeof(DateTimeOffset)
            || underlying == typeof(Guid);
    }
}
