using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.UnitTests.Holdings;

public class Filing13FSubmissionParserTests
{
    private static readonly EdgarDailyIndexEntry Entry = new()
    {
        Cik = "1234",
        AccessionNumber = "0000001234-26-000001",
        DateFiled = new DateOnly(2026, 8, 14),
        FormType = "13F-HR",
    };

    private const string Submission = """
        <SEC-DOCUMENT>
        <DOCUMENT>
        <TYPE>13F-HR
        <SEQUENCE>1
        <FILENAME>primary_doc.xml
        <TEXT>
        <XML>
        <?xml version="1.0"?>
        <edgarSubmission>
          <headerData><cik>0000001234</cik></headerData>
          <formData>
            <coverPage>
              <reportCalendarOrQuarter>06-30-2026</reportCalendarOrQuarter>
              <isAmendment>false</isAmendment>
              <filingManager><name>Example Manager</name></filingManager>
            </coverPage>
            <summaryPage><tableEntryTotal>2</tableEntryTotal><tableValueTotal>300</tableValueTotal></summaryPage>
          </formData>
        </edgarSubmission>
        </XML>
        </TEXT>
        </DOCUMENT>
        <DOCUMENT>
        <TYPE>INFORMATION TABLE
        <SEQUENCE>2
        <FILENAME>positions.xml
        <TEXT>
        <XML>
        <?xml version="1.0"?>
        <informationTable>
          <infoTable>
            <cusip>111111111</cusip><value>100</value>
            <shrsOrPrnAmt><sshPrnamt>10</sshPrnamt><sshPrnamtType>SH</sshPrnamtType></shrsOrPrnAmt>
            <otherManager>1,2</otherManager><investmentDiscretion>DFND</investmentDiscretion>
            <votingAuthority><Sole>8</Sole><Shared>1</Shared><None>1</None></votingAuthority>
          </infoTable>
          <infoTable>
            <cusip>222222222</cusip><value>200</value>
            <shrsOrPrnAmt><sshPrnamt>20</sshPrnamt><sshPrnamtType>PRN</sshPrnamtType></shrsOrPrnAmt>
            <putCall>PUT</putCall>
          </infoTable>
        </informationTable>
        </XML>
        </TEXT>
        </DOCUMENT>
        </SEC-DOCUMENT>
        """;

    [Fact]
    public void CompleteSubmission_PreservesFiledRowsAndAttribution()
    {
        var filing = Filing13FSubmissionParser.Parse(Submission, Entry, new())?.Filing;

        filing.Should().NotBeNull();
        filing.PeriodOfReport.Should().Be(new DateOnly(2026, 6, 30));
        filing.AccessionNumber.Should().Be(Entry.AccessionNumber);
        filing.Holdings.Select(h => h.Cusip).Should().Equal("111111111", "222222222");
        filing.Holdings.Select(h => h.Shares).Should().Equal(10, 20);
        filing.Holdings[0].OtherManagers.Should().Be("1,2");
        filing.Holdings[0].VotingAuthSole.Should().Be(8);
        filing.Holdings[0].VotingAuthShared.Should().Be(1);
        filing.Holdings[0].VotingAuthNone.Should().Be(1);
        filing.Holdings[1].ShareType.Should().Be("PRN");
        filing.Holdings[1].PutCall.Should().Be("PUT");
    }

    [Fact]
    public void CompleteSubmission_ReDisseminatedEntry_PreservesFormTypeAndStatedFilingDate()
    {
        var reListed = new EdgarDailyIndexEntry
        {
            Cik = Entry.Cik,
            AccessionNumber = Entry.AccessionNumber,
            DateFiled = new DateOnly(2026, 8, 25),
            StatedFilingDate = new DateOnly(2026, 8, 3),
            FormType = "13F-HR",
        };

        var filing = Filing13FSubmissionParser.Parse(Submission, reListed, new())?.Filing;

        filing.Should().NotBeNull();
        filing.FormType.Should().Be("13F-HR");
        filing.FilingDate.Should().Be(new DateOnly(2026, 8, 25));
        filing.StatedFilingDate.Should().Be(new DateOnly(2026, 8, 3));
    }

    [Theory]
    [InlineData("</SEC-DOCUMENT>", "")]
    [InlineData("<tableEntryTotal>2", "<tableEntryTotal>3")]
    [InlineData("<tableValueTotal>300", "<tableValueTotal>301")]
    [InlineData("<cik>0000001234", "<cik>9999")]
    [InlineData("<cik>0000001234</cik>", "")]
    [InlineData("<TYPE>13F-HR", "<TYPE>13F-HR/A")]
    [InlineData("<TYPE>INFORMATION TABLE", "<TYPE>EX-99")]
    [InlineData("<isAmendment>false", "<isAmendment>true")]
    [InlineData("<tableEntryTotal>2</tableEntryTotal>", "")]
    public void IncompleteOrInconsistentSubmission_IsNotAccepted(string oldValue, string newValue)
    {
        var filing = Filing13FSubmissionParser
            .Parse(Submission.Replace(oldValue, newValue), Entry, new())
            ?.Filing;

        filing.Should().BeNull();
    }

    [Theory]
    [InlineData("<tableEntryTotal>2", "<tableEntryTotal>3")]
    [InlineData("<tableValueTotal>300", "<tableValueTotal>301")]
    [InlineData("<tableEntryTotal>2</tableEntryTotal>", "")]
    public void InconsistentDeclarations_RetainSafeFilenamesForStandaloneXml(
        string oldValue,
        string newValue
    )
    {
        var result = Filing13FSubmissionParser.Parse(
            Submission.Replace(oldValue, newValue),
            Entry,
            new()
        );

        result.Filing.Should().BeNull();
        result.ArtifactNames.Should().Equal("primary_doc.xml", "positions.xml");
    }

    [Theory]
    [InlineData("</SEC-DOCUMENT>", "")]
    [InlineData("<cik>0000001234", "<cik>9999")]
    [InlineData("<cik>0000001234</cik>", "")]
    [InlineData("<TYPE>13F-HR", "<TYPE>13F-HR/A")]
    [InlineData("primary_doc.xml", "../primary_doc.xml")]
    [InlineData("<FILENAME>positions.xml", "")]
    [InlineData("positions.xml", "../positions.xml")]
    [InlineData("<TYPE>INFORMATION TABLE", "")]
    [InlineData("</DOCUMENT>\n</SEC-DOCUMENT>", "</SEC-DOCUMENT>")]
    public void UnverifiedEnvelope_DoesNotSupplyArtifactFilenames(string oldValue, string newValue)
    {
        Filing13FSubmissionParser
            .Parse(Submission.Replace(oldValue, newValue), Entry, new())
            .Should()
            .BeNull();
    }

    [Fact]
    public void MultipleInformationTables_IncludeEveryDeclaredPosition()
    {
        var split = Submission.Replace(
            "</infoTable>\n  <infoTable>",
            """
            </infoTable></informationTable></XML></TEXT></DOCUMENT>
            <DOCUMENT>
            <TYPE>INFORMATION TABLE
            <FILENAME>second.xml
            <TEXT><XML><informationTable><infoTable>
            """
        );
        split.Should().Contain("second.xml");

        Filing13FSubmissionParser.Parse(split, Entry, new()).Filing.Holdings.Should().HaveCount(2);
    }

    [Fact]
    public void ExplicitlyEmptyAmendment_IsAcceptedWithoutAnInformationTable()
    {
        var coverEnd =
            Submission.IndexOf("</DOCUMENT>", StringComparison.Ordinal) + "</DOCUMENT>".Length;
        var empty = (Submission[..coverEnd] + "\n</SEC-DOCUMENT>")
            .Replace("<TYPE>13F-HR", "<TYPE>13F-HR/A")
            .Replace("<isAmendment>false", "<isAmendment>true")
            .Replace("<tableEntryTotal>2", "<tableEntryTotal>0")
            .Replace("<tableValueTotal>300", "<tableValueTotal>0");
        var amendment = new EdgarDailyIndexEntry
        {
            Cik = Entry.Cik,
            AccessionNumber = Entry.AccessionNumber,
            DateFiled = Entry.DateFiled,
            FormType = "13F-HR/A",
        };

        var filing = Filing13FSubmissionParser.Parse(empty, amendment, new())?.Filing;

        filing.Should().NotBeNull();
        filing.IsAmendment.Should().BeTrue();
        filing.Holdings.Should().BeEmpty();
    }

    [Fact]
    public async Task CallerCancellation_DoesNotFallBackToArtifactRequests()
    {
        using var cancellation = new CancellationTokenSource();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetDocumentContent(Entry.AccessionNumber, Entry.Cik, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<string>(cancellation.Token);
            });
        var ingestion = new Realtime13FIngestionService(
            edgar,
            new Filing13FXmlParser(),
            null,
            null,
            null,
            NullLogger<Realtime13FIngestionService>.Instance
        );

        var act = () =>
            ingestion.IngestSpecificFilings([Entry], DateOnly.MinValue, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await edgar
            .DidNotReceive()
            .GetFilingArtifactNames(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public void RecordedFinalFiling_ExplicitZerosProveNoReportedPosition()
    {
        var filing = ReadZeroPositionFiling();

        Realtime13FIngestionService.IsSourceConfirmedZeroOriginal(filing).Should().BeTrue();
    }

    [Theory]
    [InlineData("<sshPrnamt>0", "<sshPrnamt>1")]
    [InlineData("<sshPrnamt>0</sshPrnamt>", "")]
    [InlineData("<Sole>0</Sole>", "")]
    [InlineData("<Sole>0", "<Sole>bad")]
    [InlineData("<tableValueTotal>0", "<tableValueTotal>1")]
    [InlineData("<tableEntryTotal>1", "<tableEntryTotal>2")]
    [InlineData("<otherIncludedManagersCount>0", "<otherIncludedManagersCount>1")]
    [InlineData("13F HOLDINGS REPORT", "13F COMBINATION REPORT")]
    [InlineData(
        "</summaryPage>",
        "<isConfidentialOmitted>true</isConfidentialOmitted></summaryPage>"
    )]
    public void ZeroCompletion_RequiresExplicitConsistentOwnPositionEvidence(
        string oldValue,
        string newValue
    )
    {
        var filing = ReadZeroPositionFiling(oldValue, newValue);

        var confirmed =
            filing != null && Realtime13FIngestionService.IsSourceConfirmedZeroOriginal(filing);
        confirmed.Should().BeFalse();
    }

    private static Parsed13FFiling ReadZeroPositionFiling(
        string oldValue = null,
        string newValue = null
    )
    {
        var source = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Holdings",
                "13f-zero-position-submission.txt"
            )
        );
        if (oldValue != null)
            source = source.Replace(oldValue, newValue);
        var entry = new EdgarDailyIndexEntry
        {
            Cik = "1634047",
            AccessionNumber = "0001172661-23-003928",
            DateFiled = new DateOnly(2023, 11, 14),
            FormType = "13F-HR",
        };
        return Filing13FSubmissionParser.Parse(source, entry, new())?.Filing;
    }

    [Fact]
    public void DeclaredZeroPlaceholderRestatement_MarksTheCompleteSubmissionVerified()
    {
        var source = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Holdings",
                "13f-zero-restatement-submission.txt"
            )
        );
        source = source.Replace("<tableEntryTotal>1", "<tableEntryTotal>0");
        var entry = new EdgarDailyIndexEntry
        {
            Cik = "1729347",
            AccessionNumber = "0001999371-26-020307",
            DateFiled = new DateOnly(2026, 9, 10),
            FormType = "13F-HR/A",
        };

        var filing = Filing13FSubmissionParser.Parse(source, entry, new())?.Filing;

        filing.Should().NotBeNull();
        filing.CompleteSubmissionVerified.Should().BeTrue();
        filing.TableEntryTotal.Should().Be(0);
        filing.Holdings.Should().ContainSingle();
        filing.Holdings[0].Cusip.Should().Be("000000000");
    }

    [Theory]
    [InlineData("<cusip>000000000</cusip>", "<cusip>123456789</cusip>")]
    [InlineData("<cusip>000000000</cusip>", "<cusip>AAAAAAAAA</cusip>")]
    [InlineData("<sshPrnamt>0", "<sshPrnamt>1")]
    public void DeclaredZeroWithUnsafeRows_IsNotAcceptedAsACompleteSubmission(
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
        source = source
            .Replace("<tableEntryTotal>1", "<tableEntryTotal>0")
            .Replace(oldValue, newValue);
        var entry = new EdgarDailyIndexEntry
        {
            Cik = "1729347",
            AccessionNumber = "0001999371-26-020307",
            DateFiled = new DateOnly(2026, 9, 10),
            FormType = "13F-HR/A",
        };

        Filing13FSubmissionParser.Parse(source, entry, new())?.Filing.Should().BeNull();
    }

    [Fact]
    public void RecordedInconsistentSecSubmission_RetainsArtifactNamesWithoutAcceptingItsTotals()
    {
        var source = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Holdings",
                "13f-inconsistent-cover-submission.txt"
            )
        );
        var entry = new EdgarDailyIndexEntry
        {
            Cik = "1076598",
            AccessionNumber = "0000940394-21-000993",
            DateFiled = new DateOnly(2021, 5, 17),
            FormType = "13F-HR",
        };

        var result = Filing13FSubmissionParser.Parse(source, entry, new());

        result.Filing.Should().BeNull();
        result.ArtifactNames.Should().Equal("primary_doc.xml", "infotable.xml");
    }

    [Fact]
    public void RecordedSecSubmission_PreservesBothCusipsAndOtherManagerLists()
    {
        var source = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Holdings",
                "13f-complete-submission.txt"
            )
        );
        var entry = new EdgarDailyIndexEntry
        {
            Cik = "1053906",
            AccessionNumber = "0001053906-23-000008",
            DateFiled = new DateOnly(2023, 8, 11),
            FormType = "13F-HR",
        };

        var filing = Filing13FSubmissionParser.Parse(source, entry, new())?.Filing;

        filing.Should().NotBeNull();
        filing.PeriodOfReport.Should().Be(new DateOnly(2023, 6, 30));
        filing.Holdings.Should().HaveCount(119);
        filing.Holdings.Sum(h => h.Value).Should().Be(3_226_843);
        var current = filing.Holdings.Single(h => h.Cusip == "23255M204");
        var predecessor = filing.Holdings.Single(h => h.Cusip == "23255M105");
        current.Shares.Should().Be(138_403);
        current.OtherManagers.Should().Be("1,2,3,4,5");
        predecessor.Shares.Should().Be(552);
        predecessor.OtherManagers.Should().Be("1,2,3,4");
        filing.OtherManagers.Should().ContainKeys(1, 2, 3, 4, 5);
    }
}
