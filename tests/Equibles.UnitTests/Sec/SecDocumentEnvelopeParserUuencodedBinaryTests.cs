using Equibles.Sec.BusinessLogic;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// ASML's 6-K of 2025-07-16 carries no inline XBRL, but one of its uuencoded slide images spells
/// "&lt;IX:". Taking that image for inline XBRL stored it as the capture and kept the filing's
/// statements from being published as a filing without XBRL.
/// </summary>
public class SecDocumentEnvelopeParserUuencodedBinaryTests
{
    private static string Fixture() =>
        File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "Sec",
                "Fixtures",
                "submission-asml-6k-0001628280-25-034992-image-spells-ix.txt"
            )
        );

    [Fact]
    public void TryExtractXbrlEnvelope_ImageSpellingIx_FindsNoXbrl()
    {
        SecDocumentEnvelopeParser
            .TryExtractXbrlEnvelope(Fixture(), "form6-kquarterlyfilings.htm", out _, out _, out _)
            .Should()
            .BeFalse();
    }
}
