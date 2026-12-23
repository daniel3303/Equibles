using System.Globalization;
using System.Text.RegularExpressions;
using Equibles.Core.Domains;
using FluentAssertions;

namespace Equibles.UnitTests.Core.Domains;

public class PublicSuffixListTests
{
    // Registries open new suffixes (India's bank.in in 2025 moved every Indian bank), and a missing
    // one makes strangers one owner again, silently.
    [Fact]
    public void VendoredCopy_IsLessThanAYearOld()
    {
        var copied = DateOnly.ParseExact(
            Regex.Match(PublicSuffixList.Current.FirstLine, @"\d{4}-\d{2}-\d{2}").Value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture
        );

        copied
            .AddYears(1)
            .Should()
            .BeAfter(
                DateOnly.FromDateTime(DateTime.UtcNow),
                "run scripts/update-public-suffix-list.sh and commit the new list"
            );
    }
}
