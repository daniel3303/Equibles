using Equibles.Sec.BusinessLogic;

namespace Equibles.UnitTests.Sec;

/// <summary>Replays recorded EDGAR submission headers in both layouts EDGAR serves.</summary>
public class SecSubmissionFilersTests
{
    [Fact]
    public void Parse_TaggedHeader_ReadsTheFilerAndFilingDate()
    {
        var header = SecSubmissionFilers.Parse(
            File.ReadAllText(
                Path.Combine(
                    "TestAssets",
                    "Sec",
                    "Crowdfunding",
                    "c-violet-marlowe-0002165143-26-000001.hdr.sgml"
                )
            )
        );

        header.Filers.Should().Equal(new SecSubmissionFiler("0002165143", "020-37566"));
        header.FilingDate.Should().Be(new DateOnly(2026, 12, 4));
        header.FileNumberOf("2165143").Should().Be("020-37566");
    }

    [Fact]
    public void Parse_TextHeaderWithCoIssuers_KeepsEachFilersOwnFileNumber()
    {
        var header = SecSubmissionFilers.Parse(
            File.ReadAllText(
                Path.Combine(
                    "TestAssets",
                    "Sec",
                    "FormD",
                    "d-berkshire-lending-0002166715-26-000001.txt"
                )
            )
        );

        header
            .Filers.Should()
            .Equal(
                new SecSubmissionFiler("0002166715", "021-606990"),
                new SecSubmissionFiler("0002166714", "021-606990-01")
            );
        header.FilingDate.Should().Be(new DateOnly(2026, 12, 4));
        header.FileNumberOf("0002166714").Should().Be("021-606990-01");
        header.FileNumberOf("2166715").Should().Be("021-606990");
        header.FileNumberOf("320193").Should().BeNull();
    }

    // A tender offer lists its target as the subject company; only a FILER block makes a filer.
    [Fact]
    public void ListsFiler_NamesOnlyFilerBlocks_ComparedWithoutPadding()
    {
        var header = SecSubmissionFilers.Parse(
            "<SEC-HEADER>\nSUBJECT COMPANY:\n\tCOMPANY DATA:\n\t\tCENTRAL INDEX KEY:\t\t\t0000111111\n"
                + "FILER:\n\tCOMPANY DATA:\n\t\tCENTRAL INDEX KEY:\t\t\t0000999999\n</SEC-HEADER>\n"
        );

        header.ListsFiler("999999").Should().BeTrue();
        header.ListsFiler("0000111111").Should().BeFalse();
        header.ListsFiler(null).Should().BeFalse();
    }

    [Fact]
    public void Parse_IgnoresBlocksOtherThanFilers()
    {
        var header = SecSubmissionFilers.Parse(
            "<SEC-HEADER>\n<FILING-DATE>20260102\n<SUBJECT-COMPANY>\n<COMPANY-DATA>\n<CIK>0000320193\n"
                + "</COMPANY-DATA>\n<FILING-VALUES>\n<FILE-NUMBER>005-12345\n</FILING-VALUES>\n"
                + "</SUBJECT-COMPANY>\n<FILED-BY>\n<COMPANY-DATA>\n<CIK>0000102909\n</COMPANY-DATA>\n"
                + "</FILED-BY>\n</SEC-HEADER>\n<DOCUMENT>\n<FILER>\n<CIK>0000000001\n"
        );

        header.Filers.Should().BeEmpty();
        header.FilingDate.Should().Be(new DateOnly(2026, 1, 2));
    }
}
