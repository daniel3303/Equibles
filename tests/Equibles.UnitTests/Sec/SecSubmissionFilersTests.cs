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
