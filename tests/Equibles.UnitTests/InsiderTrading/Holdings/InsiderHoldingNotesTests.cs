using Equibles.InsiderTrading.Repositories.Holdings;

namespace Equibles.UnitTests.InsiderTrading.Holdings;

// Notes of filed Forms 4, shortened: a note joins two reports only when it names one holder.
public class InsiderHoldingNotesTests
{
    private static readonly InsiderHolderDirectory Persons =
        InsiderHolderDirectory.OfReportingPersons([
            ("1", "Artal Participations S.a r.l."),
            ("2", "GOLDSMITH GEORGE JAY"),
            ("3", "GREGOIRE SYLVIE"),
            ("4", "Gibson Daniel Patrick"),
            ("5", "TCO GROUP HOLDINGS, L.P."),
            ("6", "IGNITE AGGREGATOR LP"),
            ("7", "EMG Holdings, L.P."),
            ("8", "Sylebra Capital LLC"),
            ("9", "Alpha Fund LP"),
            ("10", "Beta Fund LP"),
            ("11", "BETA FUND, L.P."),
            ("12", "Cerberus Capital Management, L.P."),
            ("13", "ONE CAPITAL MANAGEMENT, LLC"),
        ]);

    [Theory]
    [InlineData("These securities are directly held by Artal Participations S.à r.l.", "1")]
    [InlineData("Securities held by George Jay Goldsmith, the Reporting Person's spouse.", "2")]
    [InlineData("On June 3, 2026 TCO Group Holdings, L.P. directly holds 5,000 shares.", "5")]
    // Short names in brackets stand between the name and its verb (Albertsons).
    [InlineData(
        "Cerberus Capital Management, L.P. (\"CCM\" and, along with its affiliates, \"Cerberus\") holds 5,000 shares of Class A common stock.",
        "12"
    )]
    // The name is the end of a longer one, or names who manages the holder.
    [InlineData("The Jane Doe 2026 Alpha Fund LP directly holds 5,000 shares.", null)]
    [InlineData("SR One Capital Management, LLC directly holds 5,000 shares.", null)]
    [InlineData("A fund managed by Alpha Fund LP is the record holder of 5,000 shares.", null)]
    // The name goes on: the account is not the person.
    [InlineData("Shares held by the Sylvie Gregoire Roth IRA.", null)]
    // Two subjects, so the note leaves the holder open.
    [InlineData(
        "Held directly by TCO Group Holdings, L.P. if Ignite Aggregator LP consents.",
        null
    )]
    // The count beside the holder is another block's.
    [InlineData("Consists of 35,971 shares held directly by Daniel Patrick Gibson.", null)]
    [InlineData(
        "Of these 5,000 shares, 842,221 shares are owned directly by EMG Holdings, L.P.",
        null
    )]
    // Another class, or a count too short for a number in a date or a name, is another block's.
    [InlineData("5,000 Class A shares held by Alpha Fund LP.", "9")]
    [InlineData("5,000 Class B shares held by Alpha Fund LP.", null)]
    [InlineData("500 Class B shares held by Alpha Fund LP.", null)]
    [InlineData("500 shares held by Alpha Fund LP.", null)]
    // A par value is no count (Krispy Kreme).
    [InlineData(
        "These shares of common stock, par value $0.01 per share, are held and beneficially owned by Alpha Fund LP.",
        "9"
    )]
    // Two filers are registered under the name.
    [InlineData("Shares held by Beta Fund LP.", null)]
    // Named in another role.
    [InlineData("Sylebra Capital LLC is the investment manager of the fund.", null)]
    [InlineData("May be deemed to be beneficially owned by Sylebra Capital LLC.", null)]
    public void Holder_NeedsOneSubjectThatHoldsTheRowsShares(string note, string expected) =>
        InsiderHoldingNotes
            .Holder(note, [Persons], reporter: null, filedBalance: 5_000, designation: "A")
            .Should()
            .Be(expected);
}
