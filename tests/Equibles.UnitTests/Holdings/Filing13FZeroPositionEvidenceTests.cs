using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Integrations.Sec.Models;

namespace Equibles.UnitTests.Holdings;

public class Filing13FZeroPositionEvidenceTests
{
    private static readonly EdgarDailyIndexEntry Entry = new()
    {
        Cik = "1729347",
        AccessionNumber = "0001999371-26-020307",
        DateFiled = new DateOnly(2026, 9, 10),
        FormType = "13F-HR/A",
    };

    private static Parsed13FFiling Parse(string oldValue = null, string newValue = null)
    {
        var source = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Holdings",
                "13f-zero-restatement-submission.txt"
            )
        );
        if (oldValue != null)
        {
            source.Should().Contain(oldValue);
            source = source.Replace(oldValue, newValue);
        }
        return Filing13FSubmissionParser.Parse(source, Entry, new())?.Filing;
    }

    [Fact]
    public void RecordedRestatement_VerifiesAnEmptyBookWithoutClassifyingItsIdentifier()
    {
        var filing = Parse();
        filing.CompleteSubmissionVerified.Should().BeTrue();
        filing.TableEntryTotal.Should().Be(1);
        filing.TableValueTotal.Should().Be(0);
        Filing13FZeroPositionEvidence.IsRestatement(filing).Should().BeTrue();
        Filing13FZeroPositionEvidence.IsOriginal(filing).Should().BeFalse();
        filing.Holdings[0].Cusip = "037833100";
        Filing13FZeroPositionEvidence.IsRestatement(filing).Should().BeTrue();
    }

    [Theory]
    [InlineData("RESTATEMENT", "NEW HOLDINGS")]
    [InlineData("<amendmentType>RESTATEMENT</amendmentType>", "")]
    [InlineData("<reportType>13F HOLDINGS REPORT", "<reportType>13F COMBINATION REPORT")]
    [InlineData("<otherIncludedManagersCount>0", "<otherIncludedManagersCount>1")]
    [InlineData("<sshPrnamt>0</sshPrnamt>", "")]
    [InlineData("<value>0</value>", "")]
    [InlineData("<Sole>0</Sole>", "")]
    [InlineData("<Shared>0</Shared>", "")]
    [InlineData("<None>0</None>", "")]
    [InlineData("<sshPrnamt>0", "<sshPrnamt>1")]
    [InlineData("<Shared>0", "<Shared>1")]
    [InlineData("<tableEntryTotal>1", "<tableEntryTotal>2")]
    [InlineData("<tableValueTotal>0", "<tableValueTotal>1")]
    [InlineData(
        "<summaryPage>",
        "<summaryPage><isConfidentialOmitted>true</isConfidentialOmitted>"
    )]
    [InlineData(
        "<investmentDiscretion>OTR",
        "<otherManager>1</otherManager><investmentDiscretion>OTR"
    )]
    [InlineData("</SEC-DOCUMENT>", "")]
    public void UnverifiedOrNonzeroSource_DoesNotAuthorizeRemoval(string oldValue, string newValue)
    {
        var filing = Parse(oldValue, newValue);
        (filing != null && Filing13FZeroPositionEvidence.IsRestatement(filing)).Should().BeFalse();
    }

    [Fact]
    public void StandaloneOrOriginalEvidence_DoesNotAuthorizeRemoval()
    {
        var filing = Parse();
        filing.CompleteSubmissionVerified = false;
        Filing13FZeroPositionEvidence.IsRestatement(filing).Should().BeFalse();
        filing.CompleteSubmissionVerified = true;
        filing.IsAmendment = false;
        Filing13FZeroPositionEvidence.IsRestatement(filing).Should().BeFalse();
        Filing13FZeroPositionEvidence.IsOriginal(filing).Should().BeTrue();
    }

    [Fact]
    public void DeclaredZeroPlaceholderRestatement_VerifiesTheEmptyBook()
    {
        var filing = Parse("<tableEntryTotal>1", "<tableEntryTotal>0");
        filing.Should().NotBeNull();
        filing.CompleteSubmissionVerified.Should().BeTrue();
        filing.TableEntryTotal.Should().Be(0);
        filing.TableValueTotal.Should().Be(0);
        filing.Holdings.Should().ContainSingle();
        Filing13FZeroPositionEvidence
            .IsDeclaredZeroPlaceholderRestatement(filing)
            .Should()
            .BeTrue();
        Filing13FZeroPositionEvidence.IsRestatement(filing).Should().BeTrue();
    }

    [Theory]
    [InlineData("<cusip>000000000</cusip>", "<cusip>123456789</cusip>")]
    [InlineData("<cusip>000000000</cusip>", "<cusip>AAAAAAAAA</cusip>")]
    [InlineData("<cusip>000000000</cusip>", "<cusip>XXXXXXXXX</cusip>")]
    [InlineData("<cusip>000000000</cusip>", "<cusip>999999999</cusip>")]
    [InlineData("<sshPrnamt>0", "<sshPrnamt>1")]
    [InlineData("<value>0</value>", "<value>1</value>")]
    [InlineData("<otherIncludedManagersCount>0", "<otherIncludedManagersCount>1")]
    [InlineData(
        "<investmentDiscretion>OTR",
        "<otherManager>1</otherManager><investmentDiscretion>OTR"
    )]
    [InlineData("<investmentDiscretion>OTR", "<putCall>Put</putCall><investmentDiscretion>OTR")]
    [InlineData(
        "<summaryPage>",
        "<summaryPage><isConfidentialOmitted>true</isConfidentialOmitted>"
    )]
    [InlineData("<sshPrnamt>0</sshPrnamt>", "")]
    [InlineData("<value>0</value>", "")]
    [InlineData("<Sole>0</Sole>", "")]
    [InlineData("RESTATEMENT", "NEW HOLDINGS")]
    public void DeclaredZeroPlaceholder_RefusesUnsafeOrIncompleteRows(
        string oldValue,
        string newValue
    )
    {
        var source = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Holdings",
                "13f-zero-restatement-submission.txt"
            )
        );
        source.Should().Contain("<tableEntryTotal>1");
        source = source.Replace("<tableEntryTotal>1", "<tableEntryTotal>0");
        source.Should().Contain(oldValue);
        source = source.Replace(oldValue, newValue);
        var filing = Filing13FSubmissionParser.Parse(source, Entry, new())?.Filing;
        (filing != null && Filing13FZeroPositionEvidence.IsRestatement(filing)).Should().BeFalse();
        (
            filing != null
            && Filing13FZeroPositionEvidence.IsDeclaredZeroPlaceholderRestatement(filing)
        )
            .Should()
            .BeFalse();
    }

    [Fact]
    public void DeclaredZeroWithNoHoldings_DoesNotAuthorizeRemoval()
    {
        var filing = Parse("<tableEntryTotal>1", "<tableEntryTotal>0");
        filing.Holdings.Clear();
        filing.CompleteSubmissionVerified = true;
        Filing13FZeroPositionEvidence
            .IsDeclaredZeroPlaceholderRestatement(filing)
            .Should()
            .BeFalse();
        Filing13FZeroPositionEvidence.IsRestatement(filing).Should().BeFalse();
    }

    [Fact]
    public void DeclaredZeroPlaceholder_DoesNotClassifyAnOriginal()
    {
        var filing = Parse("<tableEntryTotal>1", "<tableEntryTotal>0");
        filing.IsAmendment = false;
        filing.AmendmentType = null;
        Filing13FZeroPositionEvidence
            .IsDeclaredZeroPlaceholderRestatement(filing)
            .Should()
            .BeFalse();
        Filing13FZeroPositionEvidence.IsRestatement(filing).Should().BeFalse();
    }
}
