using System.Text.Json;
using Equibles.Holdings.HostedService.Models;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>The source fields whose absence cannot be inferred from a parsed zero.</summary>
internal sealed record LateSourcePart(
    string Managers,
    OtherManagerIdentity Identity,
    string Discretion,
    long? Sole,
    long? Shared,
    long? None,
    long? Shares,
    long? Value,
    string Title
)
{
    internal static LateSourcePart Read(Dictionary<string, string> source, ImportContext context)
    {
        string Field(string key) => source.GetValueOrDefault(key)?.Trim();
        long? Number(string key) => long.TryParse(Field(key), out var value) ? value : null;
        var managers = Field("OTHERMANAGER");
        var (number, _) = HoldingsParsingHelper.ParseOtherManagerAttribution(managers);
        var identity = number.HasValue
            ? context
                .OtherManagers.GetValueOrDefault(Field("ACCESSION_NUMBER"))
                ?.GetValueOrDefault(number.Value)
            : null;
        return new LateSourcePart(
            managers,
            identity,
            Field("INVESTMENTDISCRETION"),
            Number("VOTING_AUTH_SOLE"),
            Number("VOTING_AUTH_SHARED"),
            Number("VOTING_AUTH_NONE"),
            Number("SSHPRNAMT"),
            Number("VALUE"),
            Field("TITLEOFCLASS")
        );
    }

    internal static bool Agrees(string one, string other)
    {
        static string[] Provenance(string json)
        {
            var parts = JsonSerializer.Deserialize<LateSourcePart[]>(json);
            if (
                parts.Length == 0
                || parts.Any(part =>
                    part.Value is not > 0
                    || part.Shares is not > 0
                    || part.Managers == null
                    || string.IsNullOrEmpty(part.Discretion)
                    || part.Sole == null
                    || part.Shared == null
                    || part.None == null
                )
            )
                return null;
            return parts
                .Select(part =>
                    JsonSerializer.Serialize(
                        part with
                        {
                            Title = null,
                            Shares = null,
                            Value = null,
                        }
                    )
                )
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
        return Provenance(one) is { } left
            && Provenance(other) is { } right
            && left.SequenceEqual(right);
    }
}
