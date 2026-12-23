namespace Equibles.EquityMarkets.BusinessLogic.Directory;

internal static class FirdsIssuerReference
{
    private static readonly Lazy<HashSet<string>> OperatorLeis = new(ReadOperators);

    internal static bool IsVenueOperator(string lei) => OperatorLeis.Value.Contains(lei);

    // GLEIF ISO 20275 Entity Legal Forms Code List v1.6, 19 February 2026.
    // These are legal form pairs, never a classification based on company or instrument names.
    internal static LegalForms PublicPrivateForms(string jurisdiction) =>
        jurisdiction switch
        {
            "AT" => new(["EQOV"], ["AXSB"]),
            "BE" => new(["R85P"], ["3W7E", "N5NT"]),
            "CZ" => new(["6CQN"], ["9HLU"]),
            "DE" => new(["6QQB"], ["2HBR", "63KS"]),
            "DK" => new(["ZRPO"], ["H8VP"]),
            "EE" => new(["9LJA"], ["JC0Y"]),
            "ES" => new(["5RDO"], ["DP3Q", "R6UT"]),
            "FI" => new(["K6VE"], ["DKUW"]),
            "FR" => new(["QVPB", "5VCF", "K65D"], ["V9QP", "6CHY"]),
            "GB" => new(["B6ES"], ["H0PO"]),
            "GR" => new(["W2NK"], ["H6OR", "QCA0"]),
            "HU" => new(["8UEG"], ["BKUX", "P9F2"]),
            "IE" => new(["VYAX"], ["MNQ7"]),
            "IS" => new(["E4KB"], ["M8SS"]),
            "IT" => new(["P418"], ["OV32"]),
            "LT" => new(["81KA"], ["BPLS"]),
            "LV" => new(["VJBO"], ["ES2D"]),
            "NL" => new(["B5PM"], ["54M6"]),
            "NO" => new(["IQGE"], ["YI42"]),
            "PL" => new(["FJ0E"], ["O7XB", "B21W"]),
            "PT" => new(["DFE5"], ["USOG"]),
            "RO" => new(["ANDT"], ["XHN1"]),
            "SE" => null, // XJHM covers both public and private Aktiebolag.
            _ => null,
        };

    private static HashSet<string> ReadOperators()
    {
        // 14 December 2026 release. The notice and source are in Directory/Reference/README.md.
        using var stream = typeof(FirdsIssuerReference).Assembly.GetManifestResourceStream(
            "Firds.MicLei.20261214.csv"
        );
        using var reader = new StreamReader(stream);
        var header = reader.ReadLine();
        while (header?.StartsWith('#') == true)
            header = reader.ReadLine();
        if (header != "LEI,MIC")
            throw new InvalidDataException("The MIC-to-LEI reference has an unknown header.");
        var result = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } row)
        {
            if (row.Length != 25 || row[20] != ',')
                throw new InvalidDataException("The MIC-to-LEI reference has an invalid row.");
            result.Add(row[..20]);
        }
        return result;
    }

    internal sealed record LegalForms(string[] Public, string[] Private)
    {
        public bool IsPublic(string code) => Public.Contains(code, StringComparer.Ordinal);

        public bool IsPrivate(string code) => Private.Contains(code, StringComparer.Ordinal);
    }
}
