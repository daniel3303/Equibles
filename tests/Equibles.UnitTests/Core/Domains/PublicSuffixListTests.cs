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

    private const string Whole = """
        // Copied on 2026-12-23
        // ===BEGIN ICANN DOMAINS===
        com
        *.ck
        !www.ck
        // ===END ICANN DOMAINS===
        // ===BEGIN PRIVATE DOMAINS===
        cloudfront.net
        // ===END PRIVATE DOMAINS===
        """;

    // Each damage taken out of a list that reads: without its private part, for one, every
    // customer of a platform would count as a server operator of their own.
    [Theory]
    [InlineData("// ===BEGIN PRIVATE DOMAINS===", "")]
    [InlineData("// ===END PRIVATE DOMAINS===", "")]
    [InlineData("// ===END ICANN DOMAINS===", "// ===END PRIVATE DOMAINS===")]
    [InlineData("cloudfront.net", "")]
    [InlineData("cloudfront.net", "<html>")]
    [InlineData("cloudfront.net", "cloud front.net")]
    [InlineData("cloudfront.net", "cloudfront..net")]
    [InlineData("*.ck", "a.*.ck")]
    [InlineData("// Copied on 2026-12-23", "// Copied on 2026-12-23\ncom")]
    public void Read_DamagedList_IsRefused(string part, string damage)
    {
        var whole = () => PublicSuffixList.Read(new StringReader(Whole));
        var damaged = () => PublicSuffixList.Read(new StringReader(Whole.Replace(part, damage)));

        whole.Should().NotThrow();
        damaged.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Read_EmptyFile_IsRefused()
    {
        var read = () => PublicSuffixList.Read(new StringReader(""));

        read.Should().Throw<InvalidDataException>();
    }
}
