using Equibles.Sec.BusinessLogic;

namespace Equibles.UnitTests.Sec;

// EDGAR serves the header two ways: the tagged .hdr.sgml and the "SEC FILE NUMBER:" text of a
// full submission. Both are real captures.
public class SecSubmissionHeaderFileNumberTests
{
    private const string Assets = "TestAssets/Sec/OfferingNotices";

    [Fact]
    public void FileNumber_TaggedHeader_ReadsTheFileNumberTag()
    {
        var header = File.ReadAllText($"{Assets}/0001446275-26-000005.hdr.sgml");

        SecSubmissionHeader.FileNumber(header).Should().Be("020-36993");
    }

    [Fact]
    public void FileNumber_FullSubmission_ReadsTheFilerSectionLine()
    {
        var submission = File.ReadAllText($"{Assets}/0001446275-19-000003.txt");

        SecSubmissionHeader.FileNumber(submission).Should().Be("021-335529");
    }

    [Fact]
    public void FileNumber_LineQuotedOnlyAfterTheHeader_IsNull()
    {
        var submission =
            "<SEC-HEADER>0001446275-19-000003.hdr.sgml : 20190607\n</SEC-HEADER>\n"
            + "<DOCUMENT>\nSEC FILE NUMBER:\t021-335529\n</DOCUMENT>";

        SecSubmissionHeader.FileNumber(submission).Should().BeNull();
    }

    [Fact]
    public void FileNumber_MalformedValue_IsNull()
    {
        SecSubmissionHeader.FileNumber("<FILE-NUMBER>pending\n").Should().BeNull();
    }
}
