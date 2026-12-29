using System.Globalization;
using Equibles.Sec.Data.Models;

namespace Equibles.UnitTests.Sec;

public class NportDebtTermsTests
{
    [Fact]
    public void Describe_StatesEachTermWithoutRoundingInAnyCulture()
    {
        var holding = new NportHolding
        {
            DebtSectionStated = true,
            DebtMaturityDate = new DateOnly(2026, 7, 25),
            DebtCouponKind = "None",
            DebtAnnualizedRate = 16.123456789000m,
            DebtInDefault = true,
            DebtInterestInArrears = true,
            DebtInterestPaidInKind = false,
        };
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            NportDebtTerms
                .Describe(holding)
                .Should()
                .Be(
                    "maturity 2026-07-25, coupon None, annualized rate 16.123456789%, default Y, arrears Y, in kind N"
                );
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void Describe_AMissingTermIsUnknownNeverNoOrZero()
    {
        NportDebtTerms
            .Describe(new NportHolding { DebtSectionStated = true, DebtAnnualizedRate = 0.000m })
            .Should()
            .Be(
                "maturity unknown, coupon unknown, annualized rate 0%, default unknown, arrears unknown, in kind unknown"
            );
    }

    [Fact]
    public void Describe_TellsUnreadFromNoSectionFromUnusableTerms()
    {
        new bool?[] { null, false, true }
            .Select(stated =>
                NportDebtTerms.Describe(new NportHolding { DebtSectionStated = stated })
            )
            .Should()
            .Equal("not read", "no debt section", "terms unavailable");
    }

    [Theory]
    [InlineData(new[] { "unread", "unread" }, false)]
    [InlineData(new[] { "none", "none" }, false)]
    [InlineData(new[] { "none", "unread" }, true)]
    [InlineData(new[] { "stated", "none" }, true)]
    [InlineData(new[] { "stated", "unread" }, true)]
    [InlineData(new string[0], false)]
    public void NeedsColumn_WhenTheRowsWouldOtherwiseLookAlike(string[] rows, bool expected)
    {
        NportDebtTerms
            .NeedsColumn(
                rows.Select(row => new NportHolding
                    {
                        DebtSectionStated = row switch
                        {
                            "stated" => true,
                            "none" => false,
                            _ => null,
                        },
                    })
                    .ToList()
            )
            .Should()
            .Be(expected);
    }

    [Fact]
    public void UnreadNote_CountsOnlyRowsNeverLookedAt()
    {
        var read = new NportHolding { DebtSectionStated = false };
        var unread = new NportHolding();

        NportDebtTerms.UnreadNote([read]).Should().BeNull();
        NportDebtTerms.UnreadNote([read, unread]).Should().Contain("1 of the 2 rows shown");
        NportDebtTerms.UnreadNote([unread, unread]).Should().Contain("any of the rows shown");
    }
}
